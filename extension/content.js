(() => {
  const A=window.__CLA_V3_ADAPTER__; if(!A)return;
  const DeliveryStateMachine=window.__CLA_DELIVERY_STATE__?.DeliveryStateMachine;
  const sessionId='ext-'+crypto.randomUUID();
  const baseline=new WeakSet();
  const processing=new WeakSet();
  const attemptByCard=new WeakMap();
  let lastGenerating=0, lastGenerationEndedAt=Date.now(), lastUserTurnAt=Date.now(), wasGenerating=false, activeAssistant=null, auto=false, autoIssue=false, autoError='', sendBusy=false;
  const seenStop=new WeakSet();
  const seenUserTurns=new WeakSet();

  function msg(m){return new Promise(resolve=>chrome.runtime.sendMessage(m,resolve));}
  async function load(){const s=await chrome.storage.local.get(['auto','uiPosition']);auto=!!s.auto;render();restoreUiPosition(s.uiPosition);}
  function baselineExisting(){
    const cards=A.findJobCards(document); const active=A.isGenerating()?A.lastAssistantMessage():null;
    if(active){activeAssistant=active;lastGenerating=Date.now();}
    for(const c of cards)if(!active||c.assistant!==active)baseline.add(c.element);
    if(active)setTimeout(()=>consider(active),0);
  }
  function generationAllowed(){return !!activeAssistant && (A.isGenerating() || Date.now()-lastGenerating<15000);}
  function refreshGeneration(){
    const generating=A.isGenerating();
    if(generating){const latest=A.lastAssistantMessage();if(latest)activeAssistant=latest;lastGenerating=Date.now();if(activeAssistant)consider(activeAssistant);}
    else {if(wasGenerating)lastGenerationEndedAt=Date.now();if(activeAssistant && Date.now()-lastGenerating>=15000)activeAssistant=null;}
    wasGenerating=generating;
  }
  function noteTurnActivity(node){
    const el=node instanceof Element?node:node?.parentElement;
    const turn=el?.closest?.('[data-message-author-role="user"]');
    if(turn&&!seenUserTurns.has(turn)){seenUserTurns.add(turn);lastUserTurnAt=Date.now();}
  }
  function chatSettled(){const now=Date.now();return !A.isGenerating() && now-lastGenerationEndedAt>=1800 && now-lastUserTurnAt>=1800;}
  setInterval(refreshGeneration,250);

  const ui=document.createElement('div');ui.id='cla-v3-strip';Object.assign(ui.style,{position:'fixed',right:'12px',bottom:'12px',zIndex:'2147483647',font:'12px system-ui',background:'#111',color:'#eee',padding:'7px 9px',borderRadius:'8px',boxShadow:'0 2px 12px #0008',display:'flex',flexWrap:'nowrap',whiteSpace:'nowrap',gap:'7px',alignItems:'center',cursor:'grab',userSelect:'none',touchAction:'none'});document.documentElement.appendChild(ui);
  let armed=false, online=false, statusText='', pending=0;
  let activeWork=null, lastWorkReportAt=0, lastWorkReportedState=null;
  function button(label,fn){const b=document.createElement('button');b.textContent=label;Object.assign(b.style,{font:'inherit',padding:'3px 6px',cursor:'pointer',flex:'0 0 auto',whiteSpace:'nowrap'});b.onclick=fn;return b;}
  function clampUi(left,top){const r=ui.getBoundingClientRect();return {left:Math.max(4,Math.min(left,Math.max(4,window.innerWidth-r.width-4))),top:Math.max(4,Math.min(top,Math.max(4,window.innerHeight-r.height-4)))};}
  function setUiRightTop(right,top){const r=ui.getBoundingClientRect();const maxRight=Math.max(4,window.innerWidth-r.width-4);ui.style.left='auto';ui.style.bottom='auto';ui.style.right=`${Math.max(4,Math.min(right,maxRight))}px`;ui.style.top=`${Math.max(4,Math.min(top,Math.max(4,window.innerHeight-r.height-4)))}px`;}
  function applyUiPosition(pos){if(!pos)return false;const r=ui.getBoundingClientRect();if(Number.isFinite(pos.right)&&Number.isFinite(pos.top)){setUiRightTop(pos.right,pos.top);return true;}if(Number.isFinite(pos.left)&&Number.isFinite(pos.top)){const c=clampUi(pos.left,pos.top);setUiRightTop(Math.max(4,window.innerWidth-(c.left+r.width)),c.top);return true;}return false;}
  function restoreUiPosition(pos){requestAnimationFrame(()=>{if(!applyUiPosition(pos)){ui.style.left='auto';ui.style.top='auto';ui.style.right='12px';ui.style.bottom='12px';}});}
  function reclampUi(){requestAnimationFrame(()=>{if(ui.style.top&&ui.style.right&&ui.style.right!=='auto'){setUiRightTop(parseFloat(ui.style.right)||12,parseFloat(ui.style.top)||4);}});}
  let drag=null;
  ui.addEventListener('pointerdown',e=>{if(e.button!==0||e.target.closest?.('button'))return;const r=ui.getBoundingClientRect();drag={pointerId:e.pointerId,dx:e.clientX-r.left,dy:e.clientY-r.top};ui.setPointerCapture?.(e.pointerId);ui.style.cursor='grabbing';e.preventDefault();});
  ui.addEventListener('pointermove',e=>{if(!drag||e.pointerId!==drag.pointerId)return;const r=ui.getBoundingClientRect(),c=clampUi(e.clientX-drag.dx,e.clientY-drag.dy);setUiRightTop(Math.max(4,window.innerWidth-(c.left+r.width)),c.top);});
  async function finishDrag(e){if(!drag||e.pointerId!==drag.pointerId)return;drag=null;ui.style.cursor='grab';const r=ui.getBoundingClientRect();try{await chrome.storage.local.set({uiPosition:{right:Math.round(Math.max(4,window.innerWidth-r.right)),top:Math.round(r.top)}});}catch{}}
  ui.addEventListener('pointerup',finishDrag);ui.addEventListener('pointercancel',finishDrag);
  addEventListener('resize',reclampUi);
  function render(){ui.replaceChildren();ui.append(button(online?(armed?'ARMED':'DISARMED'):'LOCAL OFFLINE',async()=>{if(!online)return;const r=await msg({type:'CLA_ARM',armed:!armed});if(!r?.error)armed=!!r.armed;render();}),button(auto?'AUTO':'AUTO OFF',async()=>{const next=!auto;auto=next;autoIssue=false;autoError='';render();try{await chrome.storage.local.set({auto});}catch(e){auto=!next;statusText='AUTO SET ERROR · '+String(e).slice(0,72);render();}}),button('INITIATE',initiate));if(statusText)ui.append(document.createTextNode(statusText));if(pending>0&&(!auto||autoIssue)){const send=button('SEND',()=>deliverBatch(false));send.title=`Attach ${pending} pending result${pending===1?'':'s'} as one batch; never submits the ChatGPT draft`;ui.append(send);}if(statusText.startsWith('RUNNING'))ui.append(button('STOP',stopNow));reclampUi();}
  function initiate(){
    const text='ChatGPT Local Agent v3 is connected. Use Transport v3 only: normal machine jobs are generated as attachment files named cla-job--<job-id>.aijob; normal results are delivered back in a single batch attachment named cla-delivery--<delivery-id>.airesult containing all pending results for this chat. Do not use inline/Base64 job transport. Give every normal job a short human-readable metadata.title for supervisor progress. Validate the whole job before action 1 and use structured actions where possible.';
    try{A.stageText(text);statusText='INITIATE STAGED';}catch(e){statusText='INITIATE BLOCKED · draft';}render();
  }
  async function stopNow(){const r=await msg({type:'CLA_STOP'});armed=false;statusText=r?.error?'STOP FAILED · worker may still run':'STOPPED';render();}
  let lastHeartbeat=0;
  async function poll(){const h=await msg({type:'CLA_HEALTH'});online=!!h?.ok;armed=!!h?.armed;if(online&&Date.now()-lastHeartbeat>5000){lastHeartbeat=Date.now();msg({type:'CLA_HEARTBEAT',url:chatKey(location.href)});} if(!online){statusText='';pending=0;render();return;}await reconcileVisibleAttempts();const s=await msg({type:'CLA_STATUS'});const w=s?.worker;const jid=w?.jobId??w?.job_id;const ca=w?.currentAction??w?.current_action;const ta=w?.totalActions??w?.total_actions;const aid=w?.actionId??w?.action_id;const cur=Number.isInteger(ca)?ca+1:null;const total=Number.isInteger(ta)?ta:null;const action=aid?` · ${String(aid).slice(0,24)}`:'';statusText=s?.worker_error?'ERROR · worker':(jid?`RUNNING${cur&&total?` ${cur}/${total}`:''}${action}`:'');const d=await msg({type:'CLA_DELIVERABLE'});const items=Array.isArray(d?.items)?d.items:[];pending=items.filter(forThisChat).length;if(d?.error)statusText='ERROR · '+String(d.error).slice(0,90);if(auto&&autoIssue&&autoError)statusText=`AUTO ERROR: ${autoError}`;render();if(auto&&pending>0&&!sendBusy&&!autoIssue)deliverBatch(true);}
  setInterval(poll,1200);poll();

  async function consider(root){if(!generationAllowed())return;const am=A.assistantMessageFor(root);if(am===activeAssistant&&A.stopMarkerIn(am)&&!seenStop.has(am)){seenStop.add(am);await stopNow();}
    for(const card of A.findJobCards(root)){if(card.assistant!==activeAssistant||baseline.has(card.element)||processing.has(card.element))continue;processing.add(card.element);try{
      let attemptId=attemptByCard.get(card.element);if(!attemptId){attemptId='card-'+crypto.randomUUID();attemptByCard.set(card.element,attemptId);}
      const discovery=await msg({type:'CLA_DISCOVER',attemptId,jobId:card.jobId,filename:card.filename,sourceUrl:card.sourceUrl||null,chatIdentity:chatKey(location.href)});
      if(discovery?.already){baseline.add(card.element);continue;}
      let permit; do{permit=await msg({type:'CLA_CLICKING',attemptId,jobId:card.jobId,filename:card.filename,sourceUrl:card.sourceUrl||null});if(permit?.busy)await new Promise(r=>setTimeout(r,250));}while(permit?.busy&&generationAllowed());
      if(!permit?.ok)throw new Error('download click gate unavailable');
      baseline.add(card.element);card.element.click();
    }finally{processing.delete(card.element);}}
  }
  const obs=new MutationObserver(ms=>{for(const m of ms){noteTurnActivity(m.target);for(const n of m.addedNodes){noteTurnActivity(n);const el=n instanceof Element?n:n.parentElement;if(el)consider(el);}}});
  baselineExisting();obs.observe(document.documentElement,{childList:true,subtree:true});

  function chatKey(url){try{const u=new URL(url,location.href);return u.origin+u.pathname.replace(/\/$/,'');}catch{return url||'';}}
  function currentWorkState(){
    if(!activeWork)return null;
    if(A.isGenerating())return 'RUNNING';
    const assistants=[...document.querySelectorAll('[data-message-author-role="assistant"]')];
    const latest=assistants[assistants.length-1];
    if(latest && latest!==activeWork.assistantAtStart && (latest.textContent||'').trim().length>0)return 'COMPLETED';
    return 'WAITING_FOR_USER';
  }
  async function reportWork(force=false){
    if(!activeWork)return;
    const state=currentWorkState()||'UNKNOWN';const now=Date.now();
    if(!force&&state===lastWorkReportedState&&now-lastWorkReportAt<3000)return;
    lastWorkReportAt=now;lastWorkReportedState=state;
    await msg({type:'CLA_WORK_REPORT',workId:activeWork.workId,state,conversationUrl:location.origin+location.pathname});
  }
  async function executeWorkCommand(command){
    const payload=command?.payload||{};const workId=payload.work_id||command?.work_id;if(!workId)throw new Error('Work command has no work_id');
    if(command.type==='work.spawn'){
      activeWork={workId,assistantAtStart:A.lastAssistantMessage(),startedAt:Date.now()};lastWorkReportedState=null;
      const result=await A.startWork({...payload,work_id:workId});await reportWork(true);return {...result,state:'RUNNING',conversation_url:location.origin+location.pathname};
    }
    if(!activeWork)activeWork={workId,assistantAtStart:A.lastAssistantMessage(),startedAt:Date.now()};
    if(command.type==='work.send'){const result=await A.sendWorkFollowup(payload.prompt||'');await reportWork(true);return {...result,state:'RUNNING',conversation_url:location.origin+location.pathname};}
    if(command.type==='work.stop'){const result=await A.stopWork();activeWork=null;await msg({type:'CLA_WORK_REPORT',workId,state:'STOPPED',conversationUrl:location.origin+location.pathname});return result;}
    if(command.type==='work.close'){try{await msg({type:'CLA_WORK_REPORT',workId,state:'CLOSED',conversationUrl:location.origin+location.pathname});}finally{activeWork=null;lastWorkReportedState='CLOSED';}return {state:'CLOSED',conversation_url:location.origin+location.pathname};}
    throw new Error(`Unsupported Work command ${command.type}`);
  }
  setInterval(()=>{reportWork(false).catch(()=>{});},1000);
  function itemChatIdentity(item){return item?.chat_identity??item?.chatIdentity??null;}
  function itemJobId(item){return item?.job_id??item?.jobId??null;}
  function forThisChat(item){const id=itemChatIdentity(item);return !!id&&chatKey(id)===chatKey(location.href);}

  // Legacy per-result attempts are retained only so already-visible pre-batch result
  // messages can still be ACKed after an upgrade/reload. New deliveries use deliveryBatches.
  async function resultAttempts(){const s=await chrome.storage.local.get(['resultAttempts']);return (s?.resultAttempts&&typeof s.resultAttempts==='object')?s.resultAttempts:{};}
  async function clearResultAttempt(jobId){const all=await resultAttempts();if(Object.prototype.hasOwnProperty.call(all,jobId)){delete all[jobId];await chrome.storage.local.set({resultAttempts:all});}}
  async function deliveryBatches(){const s=await chrome.storage.local.get(['deliveryBatches']);return (s?.deliveryBatches&&typeof s.deliveryBatches==='object')?s.deliveryBatches:{};}
  async function putDeliveryBatch(deliveryId,patch){const all=await deliveryBatches();all[deliveryId]={...(all[deliveryId]||{}),...patch,deliveryId,updatedAt:Date.now()};await chrome.storage.local.set({deliveryBatches:all});return all[deliveryId];}
  async function clearDeliveryBatch(deliveryId){const all=await deliveryBatches();if(Object.prototype.hasOwnProperty.call(all,deliveryId)){delete all[deliveryId];await chrome.storage.local.set({deliveryBatches:all});}}
  async function ackBatch(rec,visibleProof){let ok=true;const remaining=[];for(const jobId of rec.members||[]){const r=await msg({type:'CLA_ACK_RESULT',jobId,sessionId:rec.sessionId||sessionId,visibleProof:!!visibleProof});if(r?.error||r?.ok===false){ok=false;remaining.push(jobId);}}if(!ok){await putDeliveryBatch(rec.deliveryId,{members:remaining});return false;}await clearDeliveryBatch(rec.deliveryId);return true;}
  async function releaseBatch(rec){for(const jobId of rec.members||[])try{await msg({type:'CLA_RELEASE_RESULT',jobId,sessionId:rec.sessionId||sessionId});}catch{}await clearDeliveryBatch(rec.deliveryId);}
  let lastResultReconcile=0;
  async function reconcileVisibleAttempts(force=false){
    if(!force&&Date.now()-lastResultReconcile<1000)return;lastResultReconcile=Date.now();
    // Backward-compatible ACK for pre-batch individual deliveries.
    const old=await resultAttempts();
    for(const [jobId,rec] of Object.entries(old)){
      if(!rec||!forThisChat({chat_identity:rec.chatIdentity})||!rec.filename)continue;
      if(A.filenameVisibleInUserMessage(rec.filename)){
        const r=await msg({type:'CLA_ACK_RESULT',jobId,sessionId:rec.sessionId||sessionId,visibleProof:true});
        if(!r?.error&&r?.ok!==false)await clearResultAttempt(jobId);
      }
    }
    // A batch filename is the visible proof for every member leased into that batch.
    const batches=await deliveryBatches();
    for(const [deliveryId,rec] of Object.entries(batches)){
      if(!rec||!forThisChat({chat_identity:rec.chatIdentity})||!rec.filename)continue;
      if(A.filenameVisibleInUserMessage(rec.filename)){await ackBatch({...rec,deliveryId},true);continue;}
      // If a browser died after claim/attach but before submission, do not strand leases forever.
      // After the server-side 10 minute lease should have expired, release best-effort and rebuild
      // a fresh batch from the authoritative deliverable list.
      if(Date.now()-(rec.updatedAt||0)>660000)await releaseBatch({...rec,deliveryId});
    }
  }

  msg({type:'CLA_PAGE_READY',chatIdentity:chatKey(location.href)});

  async function retryPersistedJob(attemptId,jobId,filename,sourceUrl){
    let cards=A.findJobCards(document).filter(x=>x.jobId===jobId&&x.filename===filename);
    if(sourceUrl)cards=cards.filter(x=>x.sourceUrl===sourceUrl);
    const card=cards.length?cards[cards.length-1]:null;if(!card)return {ok:false,error:'matching card not currently in DOM'};
    let permit; do{permit=await msg({type:'CLA_CLICKING',attemptId,jobId,filename,sourceUrl:card.sourceUrl||sourceUrl||null});if(permit?.busy)await new Promise(r=>setTimeout(r,250));}while(permit?.busy);
    if(!permit?.ok)return {ok:false,error:'click gate unavailable'}; card.element.click(); return {ok:true};
  }
  chrome.runtime.onMessage.addListener((m,_sender,sendResponse)=>{if(m?.type!=='CLA_RETRY_JOB')return;retryPersistedJob(m.attemptId,m.jobId,m.filename,m.sourceUrl||null).then(sendResponse).catch(e=>sendResponse({ok:false,error:String(e)}));return true;});
  chrome.runtime.onMessage.addListener((m,_sender,sendResponse)=>{
    if(m?.type==='CLA_PING'){sendResponse({ok:true});return true;}
    if(m?.type==='CLA_WORK_RESTORE'){activeWork={workId:m.workId,assistantAtStart:A.lastAssistantMessage(),startedAt:Date.now()};lastWorkReportedState=null;reportWork(true).then(()=>sendResponse({ok:true,state:currentWorkState()||'UNKNOWN'})).catch(e=>sendResponse({ok:false,error:String(e)}));return true;}
    if(m?.type!=='CLA_WORK_COMMAND')return;
    executeWorkCommand(m.command).then(sendResponse).catch(e=>sendResponse({ok:false,error:String(e)}));return true;
  });

  function makeDeliveryId(){return 'd-'+crypto.randomUUID();}
  function buildBundle(deliveryId,chatIdentity,results){return JSON.stringify({protocol_version:3,delivery_id:deliveryId,chat_identity:chatIdentity,created_at:new Date().toISOString(),result_count:results.length,results},null,2);}
  async function deliverBatch(fromAuto){if(sendBusy)return;sendBusy=true;let batchRec=null;let deliveryMachine=null;try{
      if(fromAuto&&A.composerHasDraft()){statusText='AUTO WAIT · draft';autoIssue=false;autoError='';render();return;}
      if(!chatSettled()){statusText='WAIT_CHATGPT_IDLE';autoIssue=false;render();return;}
      await reconcileVisibleAttempts(true);
      const d=await msg({type:'CLA_DELIVERABLE'});const items=(Array.isArray(d?.items)?d.items:[]).filter(forThisChat);if(!items.length)return;
      if(fromAuto){const permit=await msg({type:'CLA_AUTO_SEND_PERMIT'});if(!permit?.ok){auto=false;await chrome.storage.local.set({auto:false});statusText='AUTO PAUSED · flood protection';render();return;}}
      const deliveryId=makeDeliveryId();const filename=`cla-delivery--${deliveryId}.airesult`;const members=[];const results=[];
      for(const item of items){
        const jobId=itemJobId(item);if(!jobId)continue;
        const c=await msg({type:'CLA_CLAIM_RESULT',jobId,sessionId});
        if(c?.error){if(String(c.error).includes('LEASE_UNAVAILABLE'))continue;throw new Error(c.error);}
        let parsed;try{parsed=JSON.parse(c.text);}catch{await msg({type:'CLA_RELEASE_RESULT',jobId,sessionId});throw new Error(`invalid result JSON for ${jobId}`);}
        if((parsed?.job_id??parsed?.jobId)!==jobId){await msg({type:'CLA_RELEASE_RESULT',jobId,sessionId});throw new Error(`result identity mismatch for ${jobId}`);}
        members.push(jobId);results.push(parsed);
      }
      if(!members.length)return;
      const chatIdentity=chatKey(location.href);const text=buildBundle(deliveryId,chatIdentity,results);
      deliveryMachine=DeliveryStateMachine?new DeliveryStateMachine():null;if(deliveryMachine)deliveryMachine.begin(deliveryId,filename,members);
      batchRec=await putDeliveryBatch(deliveryId,{filename,sessionId,chatIdentity,members,stage:'CLAIMED',fromAuto:!!fromAuto});
      try{
        await A.attachResult(filename,text);if(deliveryMachine)deliveryMachine.attached();batchRec=await putDeliveryBatch(deliveryId,{stage:'ATTACHED'});
        if(!fromAuto){statusText='RESULT STAGED';autoIssue=false;autoError='';return;}
        if(deliveryMachine)deliveryMachine.submitting();batchRec=await putDeliveryBatch(deliveryId,{stage:'SUBMITTING'});await A.submitAndVerify(filename);
        // submitAndVerify only succeeds after the exact attachment filename is visible in a user
        // message, so use that as visible proof for every batch member.
        if(deliveryMachine)deliveryMachine.visibleProof();const acked=await ackBatch({...batchRec,deliveryId,filename,sessionId,chatIdentity,members},true);if(!acked)throw new Error('partial batch ACK; visible proof retained for recovery');if(deliveryMachine)deliveryMachine.ack();
        autoIssue=false;autoError='';
      }
      catch(e){
        if(A.filenameVisibleInUserMessage(filename)){if(deliveryMachine)deliveryMachine.visibleProof();const acked=await ackBatch({...batchRec,deliveryId,filename,sessionId,chatIdentity,members},true);if(acked){if(deliveryMachine)deliveryMachine.ack();autoIssue=false;autoError='';return;}throw e;}
        if(deliveryMachine)deliveryMachine.release();await releaseBatch({...batchRec,deliveryId,filename,sessionId,chatIdentity,members});throw e;
      }
    }catch(e){autoIssue=true;autoError=String(e?.message||e).slice(0,96);statusText='ERROR · result batch pending · '+autoError;console.error('[CLA v3]',e);}finally{sendBusy=false;setTimeout(poll,100);render();}}

  load();
})();
