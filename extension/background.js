import {
  JOB_RE, RETRY_BACKOFF_MS, basename, jobFilename, parseJobFilename,
  validAttemptId, validJobIdentity, gateMatchesDownload, uniqueDownloadTarget,
  intakeNeedsRecovery
} from './transport-core.js';

const BASE = 'http://127.0.0.1:17372';
const RECOVERY_ALARM = 'cla-v3-download-recovery';
const COMMAND_ALARM = 'cla-v3-browser-command-poll';
const COMMAND_READY_TIMEOUT_MS = 20000;
const COMMAND_MESSAGE_TIMEOUT_MS = 120000;
let sessionToken = null;
const commandSessionId = 'extension-' + crypto.randomUUID();
let commandPolling = false;
const commandBusy = new Set();
let floodSerial = Promise.resolve();
let mutationSerial = Promise.resolve();

async function supervisor(path, options={}) {
  if (path !== '/api/v3/session' && !sessionToken) await newSession();
  const headers = new Headers(options.headers || {});
  if (sessionToken) headers.set('X-CLA-Session', sessionToken);
  if (options.body && !headers.has('Content-Type')) headers.set('Content-Type','application/json');
  let r = await fetch(BASE+path, {...options, headers});
  if (r.status === 401 && path !== '/api/v3/session') {
    sessionToken=null; await newSession(); headers.set('X-CLA-Session',sessionToken);
    r=await fetch(BASE+path,{...options,headers});
  }
  return r;
}
async function newSession() {
  const r = await fetch(BASE+'/api/v3/session',{method:'POST'});
  if (!r.ok) throw new Error(`session ${r.status}`);
  sessionToken = (await r.json()).token;
}
async function json(path, options={}) {
  const r=await supervisor(path,options); const text=await r.text(); let data=null;
  try{data=text?JSON.parse(text):null}catch{}
  if(!r.ok){const e=new Error(data?.error||data?.message||`HTTP ${r.status}`);e.status=r.status;e.code=data?.error||null;e.data=data;throw e;}
  return data;
}
async function storageState() { return await chrome.storage.local.get(['intake','auto','clickGate','spawnIntents']); }
function serializeMutation(fn) {
  const p=mutationSerial.then(fn,fn); mutationSerial=p.then(()=>undefined,()=>undefined); return p;
}
async function putIntake(attemptId, patch) {
  return serializeMutation(async()=>{
    const s=await storageState(); const intake=s.intake||{};
    intake[attemptId]={...(intake[attemptId]||{}),...patch,attemptId,updatedAt:Date.now()};
    await chrome.storage.local.set({intake}); return intake[attemptId];
  });
}
async function getIntake(attemptId) { const s=await storageState(); return s.intake?.[attemptId]||null; }
async function clearGateIf(attemptId) {
  return serializeMutation(async()=>{
    const s=await storageState(); if(s.clickGate?.attemptId===attemptId)await chrome.storage.local.remove('clickGate');
  });
}
async function pruneTerminalIntake() {
  return serializeMutation(async()=>{
    const s=await storageState(); const intake=s.intake||{}; const cutoff=Date.now()-7*24*60*60*1000; let changed=false;
    for(const [id,rec] of Object.entries(intake))if(['SUBMITTED','ERROR'].includes(rec.status)&&(rec.updatedAt||0)<cutoff){delete intake[id];changed=true;}
    if(changed)await chrome.storage.local.set({intake});
  });
}

async function currentGateAndRecord(item) {
  const s=await storageState(); const gate=s.clickGate; if(!gate?.attemptId)return null;
  const rec=s.intake?.[gate.attemptId];
  return gateMatchesDownload(item,gate,rec)?{gate,rec}:null;
}
async function bindDownload(attemptId, rec, item, {clearGate=false}={}) {
  const next=await putIntake(attemptId,{status:'DOWNLOADING',downloadId:item.id,filename:jobFilename(rec.jobId),error:null,retryAfter:null});
  if(clearGate)await clearGateIf(attemptId);
  return next;
}

chrome.downloads.onDeterminingFilename.addListener((item,suggest)=>{
  (async()=>{
    const match=await currentGateAndRecord(item);
    if(!match){suggest();return;}
    const {gate,rec}=match;
    await bindDownload(gate.attemptId,rec,item,{clearGate:true});
    suggest({filename:uniqueDownloadTarget(item.id,rec.jobId),conflictAction:'overwrite'});
  })().catch(()=>suggest());
  return true;
});

chrome.downloads.onCreated.addListener(async item=>{
  // onCreated may precede onDeterminingFilename. Bind only through the serialized click
  // gate; an arbitrary download named cla-job--*.aijob is intentionally ignored.
  try{
    const match=await currentGateAndRecord(item); if(!match)return;
    await bindDownload(match.gate.attemptId,match.rec,item,{clearGate:false});
  }catch{}
});

chrome.downloads.onChanged.addListener(async delta=>{
  if(!delta.state && !delta.error && !delta.danger)return;
  const s=await storageState(); const pair=Object.entries(s.intake||{}).find(([,v])=>v.downloadId===delta.id); if(!pair)return;
  const [attemptId,rec]=pair;
  if(delta.danger?.current && delta.danger.current!=='safe'){await putIntake(attemptId,{status:'BLOCKED_DANGER',error:`Chrome danger=${delta.danger.current}`});return;}
  if(delta.state?.current==='complete') await handleComplete(attemptId,rec,delta.id);
  else if(delta.state?.current==='interrupted') await putIntake(attemptId,{status:'INTERRUPTED',error:delta.error?.current||'download interrupted',retryAfter:Date.now()+RETRY_BACKOFF_MS});
});

async function submitReady(attemptId,rec) {
  try {
    const data=await json('/api/v3/jobs/download-complete',{method:'POST',body:JSON.stringify({job_id:rec.jobId,download_id:rec.downloadId??0,path:rec.localPath,chat_identity:rec.chatIdentity||null})});
    await putIntake(attemptId,{status:'SUBMITTED',workerStatus:data.status,error:null,retryAfter:null});
    if(Number.isInteger(rec.downloadId))try{await chrome.downloads.removeFile(rec.downloadId);}catch{}
    return true;
  } catch(e) {
    if(e?.code==='JOB_ID_CONFLICT'){await putIntake(attemptId,{status:'ERROR',error:'JOB_ID_CONFLICT',retryAfter:null});return false;}
    if(e?.code==='FILE_NOT_FOUND'){await putIntake(attemptId,{status:'RETRY_NEEDED',error:'downloaded file disappeared before worker snapshot',retryAfter:Date.now()+RETRY_BACKOFF_MS,localPath:null,downloadId:null});return false;}
    if(['DISARMED','WORKER_OFFLINE','ARM_FAILED'].includes(e?.code)||e instanceof TypeError||!e?.status||e?.status===502||e?.status===503||e?.status===504){await putIntake(attemptId,{status:'READY_TO_SUBMIT',error:String(e),retryAfter:Date.now()+RETRY_BACKOFF_MS});return false;}
    await putIntake(attemptId,{status:'ERROR',error:String(e),retryAfter:null});return false;
  }
}
async function handleComplete(attemptId,rec,downloadId) {
  const items=await chrome.downloads.search({id:downloadId});
  if(!items.length){await putIntake(attemptId,{status:'RETRY_NEEDED',error:'completed Chrome download disappeared',retryAfter:Date.now()+RETRY_BACKOFF_MS,downloadId:null,localPath:null});return;}
  const item=items[0]; const expected=jobFilename(rec.jobId);
  if(basename(item.filename)!==expected){await putIntake(attemptId,{status:'ERROR',error:`unexpected download filename ${basename(item.filename)}`});return;}
  const ready=await putIntake(attemptId,{status:'READY_TO_SUBMIT',downloadId,localPath:item.filename,error:null,retryAfter:null});
  await submitReady(attemptId,ready);
}

async function findRecentProtocolDownload(rec, excludedIds){
  const exact=jobFilename(rec.jobId); let items=[];
  try{items=await chrome.downloads.search({query:[exact]});}catch{return null;}
  const floor=(rec.updatedAt||0)-60_000;
  return items.filter(x=>
    !excludedIds.has(x.id) && basename(x.filename)===exact && (!x.startTime || Date.parse(x.startTime)>=floor) &&
    (!rec.sourceUrl || x.url===rec.sourceUrl || x.finalUrl===rec.sourceUrl)
  ).sort((a,b)=>Date.parse(b.startTime||0)-Date.parse(a.startTime||0))[0]||null;
}
async function processRecoveredItem(attemptId,rec,item){
  const fresh=await putIntake(attemptId,{status:item.state==='interrupted'?'INTERRUPTED':'DOWNLOADING',downloadId:item.id,filename:jobFilename(rec.jobId),error:item.error||null,retryAfter:item.state==='interrupted'?Date.now()+RETRY_BACKOFF_MS:null});
  if(item.danger&&item.danger!=='safe'){await putIntake(attemptId,{status:'BLOCKED_DANGER',error:`Chrome danger=${item.danger}`});return true;}
  if(item.state==='complete'){await handleComplete(attemptId,fresh,item.id);return true;}
  return true;
}
async function recoverDownloads() {
  await pruneTerminalIntake();
  const s=await storageState();
  const excludedIds=new Set(Object.values(s.intake||{}).map(x=>x.downloadId).filter(Number.isInteger));
  for(const [attemptId,rec] of Object.entries(s.intake||{})) {
    if(!intakeNeedsRecovery(rec.status))continue;
    if(['DISCOVERED','CLICKING'].includes(rec.status) && !rec.downloadId){
      const found=await findRecentProtocolDownload(rec,excludedIds);
      if(found){excludedIds.add(found.id);await processRecoveredItem(attemptId,rec,found);continue;}
      if(Date.now()-(rec.updatedAt||0)>=RETRY_BACKOFF_MS)await putIntake(attemptId,{status:'RETRY_NEEDED',error:'no Chrome download associated after persisted click window',retryAfter:Date.now()});
      continue;
    }
    if(rec.status==='READY_TO_SUBMIT'){
      if(Date.now()<(rec.retryAfter||0)||!rec.localPath)continue;
      await submitReady(attemptId,rec); continue;
    }
    if(rec.status==='RETRY_NEEDED'){
      if(Date.now()<(rec.retryAfter||0)||!Number.isInteger(rec.tabId))continue;
      try{
        const response=await chrome.tabs.sendMessage(rec.tabId,{type:'CLA_RETRY_JOB',attemptId,jobId:rec.jobId,filename:rec.filename,sourceUrl:rec.sourceUrl||null});
        if(response?.ok)await putIntake(attemptId,{status:'CLICKING',retryAfter:null});
      }catch{}
      continue;
    }
    if(!rec.downloadId || !['DOWNLOADING','INTERRUPTED','BLOCKED_DANGER'].includes(rec.status))continue;
    const items=await chrome.downloads.search({id:rec.downloadId});
    if(!items.length){await putIntake(attemptId,{status:'RETRY_NEEDED',error:'download disappeared',retryAfter:Date.now()+RETRY_BACKOFF_MS,downloadId:null,localPath:null});continue;}
    const item=items[0];
    if(item.danger&&item.danger!=='safe'){await putIntake(attemptId,{status:'BLOCKED_DANGER',error:`Chrome danger=${item.danger}`});continue;}
    if(item.state==='complete')await handleComplete(attemptId,rec,item.id);
    else if(item.state==='interrupted' && Date.now()>=(rec.retryAfter||0)){
      if(item.canResume){try{await chrome.downloads.resume(item.id);await putIntake(attemptId,{status:'DOWNLOADING',error:null});}catch(e){await putIntake(attemptId,{status:'RETRY_NEEDED',error:String(e),retryAfter:Date.now()+RETRY_BACKOFF_MS,downloadId:null});}}
      else await putIntake(attemptId,{status:'RETRY_NEEDED',retryAfter:Date.now()+RETRY_BACKOFF_MS,downloadId:null});
    }
  }
}

async function ensureRecoveryAlarm(){
  const existing=await chrome.alarms.get(RECOVERY_ALARM);
  if(!existing){try{await chrome.alarms.create(RECOVERY_ALARM,{periodInMinutes:0.5,persistAcrossSessions:true});}catch{await chrome.alarms.create(RECOVERY_ALARM,{periodInMinutes:0.5});}}
}
chrome.alarms.onAlarm.addListener(a=>{if(a.name===RECOVERY_ALARM)recoverDownloads().catch(()=>{});});
chrome.runtime.onStartup.addListener(()=>{ensureRecoveryAlarm().then(recoverDownloads).catch(()=>{});});
chrome.runtime.onInstalled.addListener(()=>{ensureRecoveryAlarm().then(recoverDownloads).catch(()=>{});});
ensureRecoveryAlarm().then(recoverDownloads).catch(()=>{});

async function ensureCommandAlarm(){
  const existing=await chrome.alarms.get(COMMAND_ALARM);
  if(!existing){try{await chrome.alarms.create(COMMAND_ALARM,{periodInMinutes:0.25,persistAcrossSessions:true});}catch{await chrome.alarms.create(COMMAND_ALARM,{periodInMinutes:0.25});}}
}

async function spawnIntentState(){
  const s=await chrome.storage.local.get(['spawnIntents']);
  return s.spawnIntents&&typeof s.spawnIntents==='object'?s.spawnIntents:{};
}
async function putSpawnIntent(commandId,patch){
  const all=await spawnIntentState();all[commandId]={...(all[commandId]||{}),...patch,updatedAt:Date.now()};await chrome.storage.local.set({spawnIntents:all});return all[commandId];
}
async function clearSpawnIntent(commandId){const all=await spawnIntentState();if(Object.hasOwn(all,commandId)){delete all[commandId];await chrome.storage.local.set({spawnIntents:all});}}
async function findSpawnTab(commandId){
  const all=await spawnIntentState();const intent=all[commandId];
  if(Number.isInteger(intent?.tabId)){try{return await chrome.tabs.get(intent.tabId);}catch{}}
  // tabs permission is intentional: it lets the extension reconcile a tab created just before a
  // service-worker crash. The command marker is ephemeral and contains no account/session data.
  try{const tabs=await chrome.tabs.query({url:['https://chatgpt.com/*','https://chat.openai.com/*']});return tabs.find(t=>String(t.url||'').includes(`cla_work=${encodeURIComponent(commandId)}`))||null;}catch{return null;}
}
async function getCommandTab(command){
  let tab=await findSpawnTab(command.command_id);
  if(tab)return tab;
  await putSpawnIntent(command.command_id,{phase:'CREATING',commandId:command.command_id,idempotencyKey:command.idempotency_key});
  tab=await chrome.tabs.create({url:`https://chatgpt.com/?cla_work=${encodeURIComponent(command.command_id)}`});
  await putSpawnIntent(command.command_id,{phase:'CREATED',tabId:tab.id,commandId:command.command_id,idempotencyKey:command.idempotency_key});
  return tab;
}
async function commandJson(path,options={}){return json(path,options);}
function sleep(ms){return new Promise(resolve=>setTimeout(resolve,ms));}
function sendMessageWithTimeout(tabId,message,timeoutMs=COMMAND_MESSAGE_TIMEOUT_MS){return new Promise((resolve,reject)=>{
  let settled=false;const timer=setTimeout(()=>{if(!settled){settled=true;reject(new Error(`tab message timeout after ${timeoutMs}ms`));}},timeoutMs);
  try{chrome.tabs.sendMessage(tabId,message,response=>{if(settled)return;settled=true;clearTimeout(timer);const e=chrome.runtime.lastError;if(e)reject(new Error(e.message));else resolve(response||{});});}
  catch(e){if(!settled){settled=true;clearTimeout(timer);reject(e);}}
});}
async function waitForContentScript(tab,timeoutMs=COMMAND_READY_TIMEOUT_MS){
  if(!Number.isInteger(tab?.id))throw new Error('target tab has no id');
  const deadline=Date.now()+timeoutMs;let lastError='content script is not ready';
  while(Date.now()<deadline){
    try{const response=await sendMessageWithTimeout(tab.id,{type:'CLA_PING'},750);if(response?.ok)return true;lastError='content script rejected readiness ping';}
    catch(e){lastError=String(e?.message||e);}
    await sleep(250);
  }
  throw new Error(`content script readiness timeout: ${lastError}`);
}
async function completeBrowserCommand(command,tab,response){
  const workState=response?.state||response?.work_state||null;
  const result=response?.result?response.result:{ok:true,state:workState,tab_id:tab?.id??null,conversation_url:response?.conversation_url||null};
  const done=await commandJson(`/api/v3/browser/commands/${encodeURIComponent(command.command_id)}/complete`,{method:'POST',body:JSON.stringify({session_id:commandSessionId,result,tab_id:tab?.id??null,conversation_url:response?.conversation_url||null,work_state:workState})});
  if(command.type==='work.spawn')await putSpawnIntent(command.command_id,{tabId:tab?.id??null,phase:'RUNNING',workId:command.work_id});
  if(command.type==='work.close'&&Number.isInteger(tab?.id)){try{await chrome.tabs.remove(tab.id);}catch{}await clearSpawnIntent(command.command_id);}
  return done;
}
async function dispatchBrowserCommand(command){
  if(!command?.command_id||commandBusy.has(command.command_id))return;
  commandBusy.add(command.command_id);
  let tab=null;
  try{
    if(command.type==='work.spawn')tab=await getCommandTab(command);
    else if(Number.isInteger(command.tab_id))tab=await chrome.tabs.get(command.tab_id);
    else if(command.work_id){
      // Follow-up/stop/close commands are created before a browser tab is selected.
      // Resolve the durable registry tab here so lifecycle commands can reach an
      // existing Work conversation after a service-worker restart.
      try{
        const work=await commandJson(`/api/v3/work/${encodeURIComponent(command.work_id)}`);
        if(Number.isInteger(work?.tab_id))tab=await chrome.tabs.get(work.tab_id);
      }catch{}
    }
    if(!tab)throw new Error('target tab is unavailable');
    if(command.type==='work.spawn')await waitForContentScript(tab);
    const claimed=await commandJson(`/api/v3/browser/commands/${encodeURIComponent(command.command_id)}/claim`,{method:'POST',body:JSON.stringify({session_id:commandSessionId,tab_id:tab.id,conversation_url:tab.url||null})});
    if(!claimed||claimed.error)return;
    await commandJson(`/api/v3/browser/commands/${encodeURIComponent(command.command_id)}/bind`,{method:'POST',body:JSON.stringify({session_id:commandSessionId,tab_id:tab.id,conversation_url:tab.url||null})});
    const response=await sendMessageWithTimeout(tab.id,{type:'CLA_WORK_COMMAND',command});
    if(response?.ok===false)throw new Error(response.error||'content adapter rejected Work command');
    await completeBrowserCommand(command,tab,response);
  }catch(e){
    try{await commandJson(`/api/v3/browser/commands/${encodeURIComponent(command.command_id)}/fail`,{method:'POST',body:JSON.stringify({session_id:commandSessionId,error:String(e),retryable:true})});}catch{}
  }finally{commandBusy.delete(command.command_id);}
}
async function restoreKnownWorkTabs(){
  try{
    const raw=await commandJson('/api/v3/work');const works=Array.isArray(raw)?raw:[];
    for(const work of works){
      if(!Number.isInteger(work.tab_id)||['CLOSED','STOPPED','FAILED'].includes(work.state))continue;
      try{await new Promise(resolve=>chrome.tabs.sendMessage(work.tab_id,{type:'CLA_WORK_RESTORE',workId:work.work_id},()=>{void chrome.runtime.lastError;resolve();}));}catch{}
    }
  }catch{}
}
async function pollBrowserCommands(){
  if(commandPolling)return;commandPolling=true;
  try{
    const raw=await commandJson('/api/v3/browser/commands/pending?limit=16');
    const commands=Array.isArray(raw)?raw:(Array.isArray(raw?.items)?raw.items:[]);
    commands.sort((a,b)=>Number(a?.state!=='QUEUED')-Number(b?.state!=='QUEUED'));
    const queued=commands.filter(command=>command?.state==='QUEUED');
    const retryable=commands.filter(command=>command?.state!=='QUEUED');
    // Fresh commands must finish their claim/bind/send path before any stale retry is attempted.
    for(const command of queued)await dispatchBrowserCommand(command);
    // A stale tab can take up to the bounded message timeout. Retry one in the background so it
    // never starves a command accepted while this poll is already in progress.
    for(const command of retryable.slice(0,1))dispatchBrowserCommand(command).catch(()=>{});
    await restoreKnownWorkTabs();
  }catch{}finally{commandPolling=false;}
}
async function reconcileBrowserCommands(){try{await commandJson('/api/v3/browser/commands/reconcile',{method:'POST',body:JSON.stringify({session_id:commandSessionId})});}catch{}}
chrome.alarms.onAlarm.addListener(a=>{if(a.name===COMMAND_ALARM)pollBrowserCommands().catch(()=>{});});
chrome.runtime.onStartup.addListener(()=>{ensureCommandAlarm().then(reconcileBrowserCommands).then(pollBrowserCommands).catch(()=>{});});
chrome.runtime.onInstalled.addListener(()=>{ensureCommandAlarm().then(reconcileBrowserCommands).then(pollBrowserCommands).catch(()=>{});});
ensureCommandAlarm().then(reconcileBrowserCommands).then(pollBrowserCommands).catch(()=>{});

function reserveAutoSend(){
  const run=async()=>{const s=await chrome.storage.local.get(['autoFlood']);const now=Date.now();const hist=(Array.isArray(s.autoFlood)?s.autoFlood:[]).filter(t=>Number.isFinite(t)&&now-t<60000);if(hist.length>=3){await chrome.storage.local.set({autoFlood:hist});return {ok:false,paused:true};}hist.push(now);await chrome.storage.local.set({autoFlood:hist});return {ok:true,count:hist.length};};
  const p=floodSerial.then(run,run);floodSerial=p.then(()=>undefined,()=>undefined);return p;
}
function validDiscovery(msg){return validAttemptId(msg.attemptId)&&validJobIdentity(msg.jobId,msg.filename);}

chrome.runtime.onMessage.addListener((msg,sender,sendResponse)=>{(async()=>{
  if(msg.type==='CLA_DISCOVER') {
    if(!validDiscovery(msg)){sendResponse({ok:false,error:'BAD_DISCOVERY'});return;}
    const prev=await getIntake(msg.attemptId);
    if(prev){sendResponse({ok:true,already:true,status:prev.status});return;}
    await putIntake(msg.attemptId,{jobId:msg.jobId,status:'DISCOVERED',filename:msg.filename,sourceUrl:msg.sourceUrl||null,chatIdentity:msg.chatIdentity||null,tabId:sender.tab?.id??null,downloadId:null,localPath:null,error:null,retryAfter:null});
    sendResponse({ok:true,already:false}); return;
  }
  if(msg.type==='CLA_PAGE_READY') {
    const tabId=sender.tab?.id??null;
    if(Number.isInteger(tabId)){
      await serializeMutation(async()=>{
        const s=await storageState();const intake=s.intake||{};let changed=false;
        for(const [id,rec] of Object.entries(intake))if(rec.chatIdentity===msg.chatIdentity&&intakeNeedsRecovery(rec.status)){intake[id]={...rec,tabId};changed=true;}
        if(changed)await chrome.storage.local.set({intake});
      });
    }
    // A newly loaded ChatGPT page is the earliest reliable readiness signal. Poll here as well as
    // on the alarm so a queued Work command is not delayed when Chrome has just restarted the worker.
    pollBrowserCommands().catch(()=>{});
    sendResponse({ok:true});return;
  }
  if(msg.type==='CLA_CLICKING') {
    if(!validDiscovery(msg)){sendResponse({ok:false,error:'BAD_CLICK'});return;}
    const rec=await getIntake(msg.attemptId); if(!rec||rec.jobId!==msg.jobId){sendResponse({ok:false,error:'UNKNOWN_ATTEMPT'});return;}
    const s=await storageState();const g=s.clickGate;
    if(g?.attemptId&&g.attemptId!==msg.attemptId&&Date.now()-(g.at||0)<10_000){sendResponse({ok:false,busy:true});return;}
    await chrome.storage.local.set({clickGate:{attemptId:msg.attemptId,jobId:msg.jobId,at:Date.now()}});
    await putIntake(msg.attemptId,{status:'CLICKING',tabId:sender.tab?.id??rec.tabId??null,sourceUrl:msg.sourceUrl||rec.sourceUrl||null});
    sendResponse({ok:true}); return;
  }
  if(msg.type==='CLA_HEALTH') { try{const h=await (await fetch(BASE+'/health')).json();sendResponse({ok:true,...h});}catch(e){sendResponse({ok:false,error:String(e)});}return; }
  if(msg.type==='CLA_ARM') { try{sendResponse(await json('/api/v3/arm',{method:'POST',body:JSON.stringify({armed:!!msg.armed})}));}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_STOP') { try{sendResponse(await json('/api/v3/stop',{method:'POST'}));}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_HEARTBEAT') { try{sendResponse(await json('/api/v3/heartbeat',{method:'POST',body:JSON.stringify({url:msg.url||null})}));}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_STATUS') { try{sendResponse(await json('/api/v3/status'));}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_AUTO_SEND_PERMIT') { try{sendResponse(await reserveAutoSend());}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_WORK_REPORT') { try{sendResponse(await json(`/api/v3/work/${encodeURIComponent(msg.workId)}/report`,{method:'POST',body:JSON.stringify({state:msg.state,tab_id:sender.tab?.id??msg.tabId??null,conversation_url:msg.conversationUrl||sender.tab?.url||null,result_path:msg.resultPath||null,error:msg.error||null})}));}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_READ_WORK_FILE') { try{sendResponse(await json('/api/v3/work/files/read',{method:'POST',body:JSON.stringify({work_id:msg.workId,path:msg.path})}));}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_DELIVERABLE') { try{const raw=await json('/api/v3/results/deliverable');const items=Array.isArray(raw)?raw:(Array.isArray(raw?.value)?raw.value:(Array.isArray(raw?.Value)?raw.Value:(Array.isArray(raw?.items)?raw.items:[])));sendResponse({items});}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_CLAIM_RESULT') {
    let claimed=false;
    try{await json(`/api/v3/results/${encodeURIComponent(msg.jobId)}/claim`,{method:'POST',body:JSON.stringify({session_id:msg.sessionId,lease_ms:600000})});claimed=true;const r=await supervisor(`/api/v3/results/${encodeURIComponent(msg.jobId)}/raw`);if(!r.ok)throw new Error(`result raw ${r.status}`);sendResponse({ok:true,text:await r.text(),filename:`cla-result--${msg.jobId}.airesult`});}
    catch(e){if(claimed)try{await json(`/api/v3/results/${encodeURIComponent(msg.jobId)}/release`,{method:'POST',body:JSON.stringify({session_id:msg.sessionId})});}catch{}sendResponse({error:String(e)});}return;
  }
  if(msg.type==='CLA_ACK_RESULT') { try{sendResponse(await json(`/api/v3/results/${encodeURIComponent(msg.jobId)}/ack`,{method:'POST',body:JSON.stringify({session_id:msg.sessionId,visible_proof:!!msg.visibleProof})}));}catch(e){sendResponse({error:String(e)});}return; }
  if(msg.type==='CLA_RELEASE_RESULT') { try{sendResponse(await json(`/api/v3/results/${encodeURIComponent(msg.jobId)}/release`,{method:'POST',body:JSON.stringify({session_id:msg.sessionId})}));}catch(e){sendResponse({error:String(e)});}return; }
})().catch(e=>sendResponse({error:String(e)}));return true;});
