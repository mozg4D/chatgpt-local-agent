(() => {
  const JOB_RE = /\bcla-job--([A-Za-z0-9][A-Za-z0-9._-]{0,79})\.aijob\b/;
  const RESULT_RE = /\bcla-result--([A-Za-z0-9][A-Za-z0-9._-]{0,79})\.airesult\b/; // legacy/single-result recovery
  const DELIVERY_RE = /\bcla-delivery--([A-Za-z0-9][A-Za-z0-9._-]{0,79})\.airesult\b/;

  function isGenerating() {
    return !!document.querySelector('[data-testid="stop-button"], button[aria-label*="Stop generating" i], button[aria-label="Stop"]');
  }
  function composer() {
    return document.querySelector('#prompt-textarea, div[contenteditable="true"][data-virtualkeyboard="true"], textarea[data-id="root"]');
  }
  function composerHasDraft() {
    const c = composer();
    if (!c) return false;
    const text = ('value' in c ? c.value : c.innerText || c.textContent || '').trim();
    return text.length > 0;
  }
  function fileInput() {
    const inputs = [...document.querySelectorAll('input[type="file"]')];
    return inputs.find(x => !x.disabled) || null;
  }
  function composerRegion() {
    const c = composer();
    if (!c) return null;
    return c.closest('form') || c.parentElement?.parentElement?.parentElement || c.parentElement || null;
  }
  function nodeEvidence(n) {
    if (!(n instanceof Element)) return '';
    return [
      n.textContent || '',
      n.getAttribute('aria-label') || '',
      n.getAttribute('title') || '',
      n.getAttribute('download') || '',
      n.getAttribute('data-testid') || '',
      n instanceof HTMLAnchorElement ? (n.href || '') : ''
    ].join(' ');
  }
  function fileCardVisible(root, filename) {
    if (!(root instanceof Element)) return false;
    // Require attachment-like/clickable DOM evidence rather than accepting arbitrary
    // plain message text that merely mentions the protocol filename.
    const selector = 'a,button,[role="button"],[aria-label],[title],[download]';
    const nodes = [];
    if (root.matches?.(selector)) nodes.push(root);
    nodes.push(...root.querySelectorAll(selector));
    return nodes.some(n => nodeEvidence(n).includes(filename));
  }
  function filenameVisibleInComposer(filename) {
    const region = composerRegion();
    if (!region) return false;
    return fileCardVisible(region, filename) || (region.textContent || '').includes(filename);
  }
  function visibleEnabled(el) {
    if (!(el instanceof HTMLElement) || el.disabled || el.getAttribute('aria-disabled') === 'true') return false;
    const r = el.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return false;
    const cs = getComputedStyle(el);
    return cs.display !== 'none' && cs.visibility !== 'hidden' && cs.pointerEvents !== 'none';
  }
  function sendButton() {
    const selector = '[data-testid="send-button"], button[aria-label="Send prompt"], button[aria-label="Send message"], button[aria-label="Send"], button[aria-label*="Send" i], button[title*="Send" i]';
    const region = composerRegion();
    const local = region ? [...region.querySelectorAll(selector)] : [];
    const global = [...document.querySelectorAll(selector)];
    const seen = new Set();
    const candidates = [...local, ...global].filter(x => !seen.has(x) && seen.add(x) && visibleEnabled(x));
    candidates.sort((a,b) => {
      const score = x => (x.getAttribute('data-testid') === 'send-button' ? 100 : 0) + (region?.contains(x) ? 20 : 0) + (/send prompt/i.test(x.getAttribute('aria-label')||'') ? 10 : 0);
      return score(b) - score(a);
    });
    return candidates[0] || null;
  }
  function filenameVisibleInUserMessage(filename) {
    return [...document.querySelectorAll('[data-message-author-role="user"]')].some(n => fileCardVisible(n, filename));
  }
  function assistantMessageFor(node) {
    if (!(node instanceof Element)) return null;
    return node.closest('[data-message-author-role="assistant"]') || node.querySelector?.('[data-message-author-role="assistant"]') || null;
  }
  function lastAssistantMessage() {
    const all=[...document.querySelectorAll('[data-message-author-role="assistant"]')];
    return all.length?all[all.length-1]:null;
  }
  function findJobCards(root) {
    const base = root instanceof Element ? root : document;
    const clickableSelector = 'a,button,[role="button"]';
    const nodes = [];
    if (base instanceof Element && base.matches?.(clickableSelector)) nodes.push(base);
    nodes.push(...(base.querySelectorAll?.(clickableSelector) || []));
    const out = []; const seen = new Set();
    for (const n of nodes) {
      if (seen.has(n)) continue; seen.add(n);
      const haystack = [n.textContent || '', n.getAttribute?.('download') || '', n.getAttribute?.('aria-label') || '', n.getAttribute?.('title') || ''].join(' ');
      const m = haystack.match(JOB_RE);
      if (!m) continue;
      const assistant = n.closest?.('[data-message-author-role="assistant"]');
      if (assistant) out.push({jobId:m[1], filename:`cla-job--${m[1]}.aijob`, element:n, assistant, sourceUrl:n instanceof HTMLAnchorElement?n.href:null});
    }
    return out;
  }
  function stopMarkerIn(root) {
    const msg = assistantMessageFor(root);
    return msg && /(^|\s)LOCAL_AGENT_STOP(\s|$)/.test(msg.textContent || '');
  }
  function stageText(text) {
    const c=composer(); if(!c) throw new Error('ChatGPT composer not found');
    if(composerHasDraft()) throw new Error('Composer already contains a user draft');
    c.focus();
    if ('value' in c) {
      const proto=Object.getPrototypeOf(c); const d=Object.getOwnPropertyDescriptor(proto,'value');
      if(d?.set)d.set.call(c,text); else c.value=text;
      c.dispatchEvent(new Event('input',{bubbles:true}));
    } else {
      c.textContent=text;
      c.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertText',data:text}));
    }
  }
  async function attachResult(filename, jsonText) {
    const input = fileInput();
    if (!input) throw new Error('ChatGPT file input not found');
    const file = new File([jsonText], filename, {type:'application/json'});
    const dt = new DataTransfer(); dt.items.add(file); input.files = dt.files;
    input.dispatchEvent(new Event('change', {bubbles:true}));
  }
  async function submitAndVerify(filename, timeoutMs=120000) {
    const deadline = Date.now()+timeoutMs;

    // File input change is asynchronous in ChatGPT/React. Do not try to submit
    // until the attachment is actually represented in the composer UI.
    while (Date.now()<deadline && !filenameVisibleInComposer(filename)) {
      if (filenameVisibleInUserMessage(filename)) return true;
      await new Promise(r=>setTimeout(r,100));
    }
    if (!filenameVisibleInComposer(filename)) throw new Error('Result attachment did not become visible in composer');

    let initiated = false;
    for (let attempt=0; attempt<3 && Date.now()<deadline && !initiated; attempt++) {
      let b;
      while (Date.now()<deadline) {
        if (filenameVisibleInUserMessage(filename)) return true;
        if (!isGenerating() && (b=sendButton()) && !b.disabled) break;
        await new Promise(r=>setTimeout(r,150));
      }
      if (!b || b.disabled) throw new Error('ChatGPT send button did not become ready');

      b.scrollIntoView?.({block:'nearest',inline:'nearest'});
      b.focus?.();
      b.click();
      const probeUntil = Math.min(deadline, Date.now()+1800);
      while (Date.now()<probeUntil) {
        if (filenameVisibleInUserMessage(filename)) return true;
        if (!filenameVisibleInComposer(filename) || isGenerating()) { initiated=true; break; }
        await new Promise(r=>setTimeout(r,100));
      }

      if (!initiated && attempt===1) {
        // React/UI builds can render the submit control outside the actual form.
        // Fall back to the composer's form rather than only button.closest('form').
        const form=b.closest?.('form') || composer()?.closest?.('form');
        if (form?.requestSubmit) {
          try { form.requestSubmit(b); } catch { try { form.requestSubmit(); } catch {} }
          const probeUntil2=Math.min(deadline,Date.now()+1800);
          while(Date.now()<probeUntil2){
            if(filenameVisibleInUserMessage(filename))return true;
            if(!filenameVisibleInComposer(filename)||isGenerating()){initiated=true;break;}
            await new Promise(r=>setTimeout(r,100));
          }
        }
      }

      if (!initiated && attempt===2) {
        // Last DOM-only fallback: drive the currently focused composer through its
        // normal Enter submit path. Synthetic keyboard input is intentionally the
        // final fallback, after click + requestSubmit, to minimize double-submit risk.
        const c=composer();
        if(c){
          c.focus();
          for(const type of ['keydown','keypress','keyup']){
            try{c.dispatchEvent(new KeyboardEvent(type,{key:'Enter',code:'Enter',bubbles:true,cancelable:true}));}catch{}
          }
          const probeUntil3=Math.min(deadline,Date.now()+1800);
          while(Date.now()<probeUntil3){
            if(filenameVisibleInUserMessage(filename))return true;
            if(!filenameVisibleInComposer(filename)||isGenerating()){initiated=true;break;}
            await new Promise(r=>setTimeout(r,100));
          }
        }
      }
    }
    if (!initiated && filenameVisibleInComposer(filename)) throw new Error('ChatGPT send control did not initiate submission');

    while (Date.now()<deadline) {
      if (filenameVisibleInUserMessage(filename)) return true;
      await new Promise(r=>setTimeout(r,200));
    }
    throw new Error('Submitted result filename did not become visible in user message');
  }

  function visibleButtons() { return [...document.querySelectorAll('button,[role="button"]')].filter(visibleEnabled); }
  function textOf(el) { return (el?.innerText || el?.textContent || el?.getAttribute?.('aria-label') || '').replace(/\s+/g,' ').trim(); }
  async function waitFor(predicate, timeoutMs=15000, intervalMs=100) {
    const deadline=Date.now()+timeoutMs;
    while(Date.now()<deadline){if(predicate())return true;await new Promise(r=>setTimeout(r,intervalMs));}
    return !!predicate();
  }
  async function ensureWorkSurface(timeoutMs=15000) {
    let radio=null;
    if(!await waitFor(()=>{
      radio=[...document.querySelectorAll('[role="radio"]')].find(x=>/\bWork\b/i.test(textOf(x)||x.getAttribute('aria-label')||''));
      return !!radio;
    },timeoutMs))throw new Error('ChatGPT Work surface control not found');
    if(radio.getAttribute('aria-checked')!=='true' && radio.getAttribute('data-state')!=='checked')radio.click();
    if(!await waitFor(()=>/What should we work on\?/i.test(document.body?.innerText||'')||radio.getAttribute('aria-checked')==='true',timeoutMs))throw new Error('ChatGPT Work surface did not become active');
  }
  async function chooseWorkModel(model) {
    if(!model)return;
    // Work currently opens with 5.6 Luna selected. Luna is the supported
    // acceptance/default path, so avoid reopening the nested selector and
    // racing its transient Select effort menu.
    if(/luna/i.test(model))return;
    const wanted=/sol/i.test(model)?/5\.6\s*Sol/i:/terra/i.test(model)?/5\.6\s*Terra/i:/luna/i.test(model)?/5\.6\s*Luna/i:null;
    if(!wanted)return;
    // Current Work UI nests model selection under the effort control. Prefer
    // the composer region over the similarly-labelled model control in the
    // side panel, and wait for the control because Work renders it after the
    // surface heading becomes visible.
    let button=null;
    const found=await waitFor(()=>{
      const region=composerRegion();
      const local=region?[...region.querySelectorAll('button,[role="button"]')].filter(visibleEnabled):[];
      button=local.find(x=>/Select effort/i.test(textOf(x))) || local.find(x=>wanted.test(textOf(x))) || visibleButtons().find(x=>/Select effort/i.test(textOf(x))) || visibleButtons().find(x=>wanted.test(textOf(x)));
      return !!button;
    },30000);
    if(!found||!button)throw new Error(`Work model control not found for ${model}`);
    // Fresh Work surfaces currently default to the requested Luna model and
    // expose it as "5.6 Luna Max". Treat that observable state as already
    // selected; reopening the nested menu only adds a render-race window.
    if(wanted.test(textOf(button))&&!/Select effort/i.test(textOf(button)))return;
    button.click();
    // On the current UI the first menu is the effort menu and exposes a
    // second-level "Select model" item. Older UI versions opened the model
    // radio items directly, so support both observable shapes.
    await waitFor(()=>[...document.querySelectorAll('[role="menuitem"]')].some(x=>visibleEnabled(x)&&/Select model/i.test(textOf(x))),5000);
    const selectModel=[...document.querySelectorAll('[role="menuitem"]')].find(x=>visibleEnabled(x)&&/Select model/i.test(textOf(x)));
    if(selectModel)selectModel.click();
    const target=await (async()=>{let found=null;await waitFor(()=>{found=[...document.querySelectorAll('[role="menuitemradio"]')].find(x=>wanted.test(textOf(x)));return !!found;},5000);return found;})();
    if(!target)throw new Error(`Requested Work model is unavailable: ${model}`);
    target.click();
  }
  async function chooseWorkReasoning(reasoning) {
    if(!reasoning)return;
    const max=/^(max|highest|xhigh|ultra)$/i.test(String(reasoning));
    if(!max)return;
    let effort=null;
    const found=await waitFor(()=>{effort=visibleButtons().find(x=>/Select effort/i.test(textOf(x)) || /Max$/i.test(textOf(x)) && /Luna|Sol|Terra|5\.5/i.test(textOf(x)));return !!effort;},30000);
    if(!found||!effort)throw new Error('Work reasoning control not found');
    // Fresh Work surfaces already expose the requested default as "5.6 Luna Max".
    // Do not reopen the effort menu in that state: current ChatGPT renders the
    // menu without a role=slider, so reopening it only creates a transient race.
    if(/Max$/i.test(textOf(effort)))return;
    effort.click();
    const slider=await (async()=>{let found=null;await waitFor(()=>{found=document.querySelector('[role="slider"]');return !!found;},5000);return found;})();
    if(!slider)throw new Error('Work reasoning slider not found');
    slider.focus();
    try{slider.dispatchEvent(new KeyboardEvent('keydown',{key:'End',code:'End',bubbles:true}));slider.dispatchEvent(new KeyboardEvent('keyup',{key:'End',code:'End',bubbles:true}));}catch{}
    const ok=await waitFor(()=>/Max(?:,\s*5\s*of\s*5)?/i.test(document.body?.innerText||''),3000);
    if(!ok)throw new Error('Requested MAX reasoning level was not confirmed by Work UI');
  }
  function workSendButton() { return visibleButtons().find(x=>x.getAttribute('aria-label')==='Send prompt' || /Send prompt/i.test(textOf(x)) || /Send message/i.test(textOf(x))); }
  async function attachFiles(paths, workId) {
    if(!Array.isArray(paths)||paths.length===0)return;
    const input=fileInput();if(!input)throw new Error('ChatGPT Work file input not found');
    const dt=new DataTransfer();
    for(const path of paths){
      const response=await new Promise(resolve=>chrome.runtime.sendMessage({type:'CLA_READ_WORK_FILE',workId,path},resolve));
      if(!response||response.error)throw new Error(response?.error||`Could not read handoff file ${path}`);
      const raw=atob(response.content_base64||'');const bytes=new Uint8Array(raw.length);for(let i=0;i<raw.length;i++)bytes[i]=raw.charCodeAt(i);
      dt.items.add(new File([bytes],response.name||path.split(/[\\/]/).pop()||'handoff.bin',{type:response.mime||'application/octet-stream'}));
    }
    input.files=dt.files;input.dispatchEvent(new Event('change',{bubbles:true}));
    if(!await waitFor(()=>[...document.querySelectorAll('body *')].some(x=>paths.some(p=>textOf(x).includes(p.split(/[\\/]/).pop()||p))),15000))throw new Error('Work handoff attachments did not become visible');
  }
  const WORKER_PREAMBLE=`You are a disposable worker in a larger autonomous engineering loop.\n\nWork only inside the assigned workspace. Do not stop merely because the obvious requested edits are complete; verify aggressively.\n\nBefore finishing, write:\n  <workspace>/.agent/RESULT.md\n  <workspace>/.agent/STATE.json\n\nRESULT.md must contain what you investigated, changes, files/commits, tests actually run and results, performance measurements when relevant, unresolved defects/risks, and a recommended next step. STATE.json must contain status, commit/head, tests, failures, artifacts, and recommended_next_action. Do not claim success if validation was skipped or failed.`;
  async function startWork(options) {
    await ensureWorkSurface();
    await chooseWorkModel(options?.model);
    await chooseWorkReasoning(options?.reasoning);
    await attachFiles(options?.handoff_files||[],options?.work_id);
    if(composerHasDraft())throw new Error('Work composer contains a user draft');
    const task=options?.goal?`/goal\n\n${WORKER_PREAMBLE}\n\n${options.prompt||''}`:`${WORKER_PREAMBLE}\n\n${options?.prompt||''}`;
    stageText(task);
    const button=await (async()=>{let found=null;await waitFor(()=>{found=workSendButton();return !!found;},10000);return found;})();
    if(!button)throw new Error('ChatGPT Work send control did not become available');
    button.click();
    if(!await waitFor(()=>isGenerating()||[...document.querySelectorAll('[data-message-author-role="user"]')].some(x=>textOf(x).includes((options.prompt||'').slice(0,80))),15000))throw new Error('ChatGPT Work task did not start');
    return {state:'RUNNING',conversation_url:location.origin+location.pathname,model:options?.model||null,reasoning:options?.reasoning||null};
  }
  async function sendWorkFollowup(prompt) {
    if(composerHasDraft())throw new Error('Work composer contains a user draft');
    stageText(prompt);const button=workSendButton();if(!button)throw new Error('ChatGPT Work send control unavailable');button.click();if(!await waitFor(()=>isGenerating(),10000))throw new Error('ChatGPT Work follow-up did not start');return {state:'RUNNING',conversation_url:location.origin+location.pathname};
  }
  async function stopWork() { const stop=document.querySelector('[data-testid="stop-button"],button[aria-label*="Stop generating" i],button[aria-label="Stop"]');if(!stop)throw new Error('ChatGPT Work is not currently generating');stop.click();await waitFor(()=>!isGenerating(),10000);return {state:'STOPPED',conversation_url:location.origin+location.pathname}; }

  window.__CLA_V3_ADAPTER__ = { JOB_RE, RESULT_RE, DELIVERY_RE, isGenerating, composerHasDraft, filenameVisibleInComposer, filenameVisibleInUserMessage, assistantMessageFor, lastAssistantMessage, findJobCards, stopMarkerIn, stageText, attachResult, submitAndVerify, startWork, sendWorkFollowup, stopWork, WORKER_PREAMBLE };
})();
