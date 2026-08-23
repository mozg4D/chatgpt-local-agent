import assert from 'node:assert/strict';

const sleep = ms => new Promise(r=>setTimeout(r,ms));
function event(){const listeners=[];return {listeners,addListener(fn){listeners.push(fn);}};}
const store={};
const downloads=[];
const removed=[];
const resumed=[];
const alarmStore=new Map();
let jobMode='ok';
let releaseCount=0;

const chrome={
  storage:{local:{
    async get(keys){const out={};for(const k of (Array.isArray(keys)?keys:[keys]))if(Object.hasOwn(store,k))out[k]=structuredClone(store[k]);return out;},
    async set(obj){for(const [k,v] of Object.entries(obj))store[k]=structuredClone(v);},
    async remove(keys){for(const k of (Array.isArray(keys)?keys:[keys]))delete store[k];}
  }},
  downloads:{
    onDeterminingFilename:event(),onCreated:event(),onChanged:event(),
    async search(q){if(Number.isInteger(q?.id))return downloads.filter(x=>x.id===q.id).map(x=>structuredClone(x));if(Array.isArray(q?.query)){return downloads.filter(x=>q.query.every(term=>[x.filename,x.url,x.finalUrl].some(v=>String(v||'').includes(term)))).map(x=>structuredClone(x));}return downloads.map(x=>structuredClone(x));},
    async removeFile(id){removed.push(id);}, async resume(id){resumed.push(id);const x=downloads.find(d=>d.id===id);if(x)x.state='in_progress';}
  },
  alarms:{onAlarm:event(),async get(name){return alarmStore.get(name)||null;},async create(name,opts){alarmStore.set(name,{name,...opts});}},
  runtime:{onStartup:event(),onInstalled:event(),onMessage:event()},
  tabs:{async sendMessage(){return {ok:false};}}
};
globalThis.chrome=chrome;

globalThis.fetch=async (url,options={})=>{
  const u=new URL(url);
  if(u.pathname==='/api/v3/session')return Response.json({token:'sim-session'});
  if(u.pathname==='/health')return Response.json({ok:true,armed:true,protocol:3});
  if(u.pathname==='/api/v3/jobs/download-complete'){
    if(jobMode==='disarmed')return Response.json({error:'DISARMED'},{status:409});
    if(jobMode==='offline')return Response.json({error:'WORKER_OFFLINE'},{status:503});
    if(jobMode==='conflict')return Response.json({error:'JOB_ID_CONFLICT'},{status:409});
    if(jobMode==='missing')return Response.json({error:'FILE_NOT_FOUND'},{status:400});
    return Response.json({disposition:'accepted',status:'VALIDATED'});
  }
  if(u.pathname.endsWith('/release')){releaseCount++;return Response.json({ok:true});}
  if(u.pathname.endsWith('/claim'))return Response.json({ok:true});
  if(u.pathname.endsWith('/raw')){
    if(jobMode==='raw-fail')return Response.json({error:'oops'},{status:500});
    return new Response('{"protocol_version":3}',{status:200,headers:{'Content-Type':'application/json'}});
  }
  if(u.pathname.includes('/results/deliverable'))return Response.json([]);
  return Response.json({ok:true,armed:true});
};

await import(`../extension/background.js?sim=${Date.now()}`);
await sleep(10);
const messageListener=chrome.runtime.onMessage.listeners[0];
const determining=chrome.downloads.onDeterminingFilename.listeners[0];
const created=chrome.downloads.onCreated.listeners[0];
const changed=chrome.downloads.onChanged.listeners[0];

function send(msg,tabId=5){return new Promise((resolve,reject)=>{let settled=false;const ret=messageListener(msg,{tab:{id:tabId}},r=>{settled=true;resolve(r);});if(ret!==true&&!settled)resolve(undefined);setTimeout(()=>{if(!settled)reject(new Error('runtime response timeout '+msg.type));},1000);});}
function determine(item){return new Promise((resolve,reject)=>{let calls=0;const timer=setTimeout(()=>reject(new Error('suggest timeout')),1000);const ret=determining(item,s=>{calls++;clearTimeout(timer);resolve({suggestion:s,calls,ret});});if(ret!==true)reject(new Error('listener must return true'));});}
function rec(attempt){return store.intake?.[attempt];}

let pass=0;async function test(name,fn){try{await fn();console.log('PASS ',name);pass++;}catch(e){console.error('FAIL ',name,e);process.exitCode=1;}}
const chat='https://chatgpt.com/c/sim';
const file='cla-job--same-id.aijob';

await test('two same job ids create independent attempts',async()=>{
  const a=await send({type:'CLA_DISCOVER',attemptId:'card-a',jobId:'same-id',filename:file,sourceUrl:null,chatIdentity:chat});
  const b=await send({type:'CLA_DISCOVER',attemptId:'card-b',jobId:'same-id',filename:file,sourceUrl:null,chatIdentity:chat});
  assert.equal(a.already,false);assert.equal(b.already,false);assert.equal(Object.keys(store.intake).length,2);
});

await test('arbitrary protocol filename with no click gate is ignored',async()=>{
  delete store.clickGate;
  await created({id:90,filename:file,url:'https://evil.example/x',referrer:'https://evil.example/'});
  assert.equal(Object.values(store.intake).some(x=>x.downloadId===90),false);
  const d=await determine({id:90,filename:file,url:'https://evil.example/x',referrer:'https://evil.example/'});
  assert.equal(d.suggestion,undefined);assert.equal(d.calls,1);
});

await test('assistant click gate binds exact download and chooses unique target',async()=>{
  const click=await send({type:'CLA_CLICKING',attemptId:'card-a',jobId:'same-id',filename:file,sourceUrl:null});assert.equal(click.ok,true);
  const item={id:7,filename:file,url:'https://cdn.example/signed',finalUrl:'https://cdn.example/signed',referrer:chat,state:'in_progress',danger:'safe',startTime:new Date().toISOString()};downloads.push(item);
  await created(item);assert.equal(rec('card-a').downloadId,7);
  const d=await determine(item);assert.equal(d.suggestion.filename,'ChatGPTLocalAgent/7/'+file);assert.equal(d.suggestion.conflictAction,'overwrite');assert.equal(store.clickGate,undefined);
});

await test('completed download persists READY_TO_SUBMIT then submits and deletes job bytes',async()=>{
  const item=downloads.find(x=>x.id===7);item.filename='C:/Downloads/ChatGPTLocalAgent/7/'+file;item.state='complete';jobMode='ok';
  await changed({id:7,state:{current:'complete'}});await sleep(10);
  assert.equal(rec('card-a').status,'SUBMITTED');assert(removed.includes(7));
});

await test('new same-id attempt remains independent after first submitted',async()=>{
  assert.equal(rec('card-b').status,'DISCOVERED');
  const click=await send({type:'CLA_CLICKING',attemptId:'card-b',jobId:'same-id',filename:file,sourceUrl:null});assert.equal(click.ok,true);
  const item={id:8,filename:file,url:'https://cdn.example/2',referrer:chat,state:'in_progress',danger:'safe',startTime:new Date().toISOString()};downloads.push(item);
  const d=await determine(item);assert.equal(d.suggestion.filename,'ChatGPTLocalAgent/8/'+file);assert.equal(rec('card-b').downloadId,8);
});

await test('DISARMED supervisor preserves local file as READY_TO_SUBMIT',async()=>{
  const item=downloads.find(x=>x.id===8);item.filename='C:/Downloads/ChatGPTLocalAgent/8/'+file;item.state='complete';jobMode='disarmed';
  await changed({id:8,state:{current:'complete'}});await sleep(10);
  assert.equal(rec('card-b').status,'READY_TO_SUBMIT');assert.equal(removed.includes(8),false);assert(rec('card-b').localPath.endsWith(file));
});

await test('503 WORKER_OFFLINE survives alarm retry and later successful handoff deletes bytes',async()=>{
  store.intake['card-b'].retryAfter=0;jobMode='offline';
  const alarm=chrome.alarms.onAlarm.listeners[0];await alarm({name:'cla-v3-download-recovery'});await sleep(10);
  assert.equal(rec('card-b').status,'READY_TO_SUBMIT');assert.equal(removed.includes(8),false);
  store.intake['card-b'].retryAfter=0;jobMode='ok';await alarm({name:'cla-v3-download-recovery'});await sleep(10);
  assert.equal(rec('card-b').status,'SUBMITTED');assert.equal(removed.includes(8),true);
});

await test('JOB_ID_CONFLICT becomes permanent intake error and keeps forensic download',async()=>{
  await send({type:'CLA_DISCOVER',attemptId:'card-c',jobId:'same-id',filename:file,sourceUrl:null,chatIdentity:chat});
  await send({type:'CLA_CLICKING',attemptId:'card-c',jobId:'same-id',filename:file,sourceUrl:null});
  const item={id:9,filename:'C:/Downloads/ChatGPTLocalAgent/9/'+file,url:'https://cdn.example/3',referrer:chat,state:'complete',danger:'safe',startTime:new Date().toISOString()};downloads.push(item);
  // bind using exact basename then complete
  item.filename=file;await determine(item);item.filename='C:/Downloads/ChatGPTLocalAgent/9/'+file;jobMode='conflict';
  await changed({id:9,state:{current:'complete'}});await sleep(10);
  assert.equal(rec('card-c').status,'ERROR');assert.equal(rec('card-c').error,'JOB_ID_CONFLICT');assert.equal(removed.includes(9),false);
});

await test('AUTO flood permit persists and fourth send is paused',async()=>{
  store.autoFlood=[];
  assert.equal((await send({type:'CLA_AUTO_SEND_PERMIT'})).ok,true);
  assert.equal((await send({type:'CLA_AUTO_SEND_PERMIT'})).ok,true);
  assert.equal((await send({type:'CLA_AUTO_SEND_PERMIT'})).ok,true);
  const fourth=await send({type:'CLA_AUTO_SEND_PERMIT'});assert.equal(fourth.ok,false);assert.equal(fourth.paused,true);assert.equal(store.autoFlood.length,3);
});

await test('raw result fetch failure releases previously acquired lease',async()=>{
  jobMode='raw-fail';const before=releaseCount;
  const r=await send({type:'CLA_CLAIM_RESULT',jobId:'same-id',sessionId:'sim-delivery'});assert(r.error);assert.equal(releaseCount,before+1);
});

console.log(`=== ${pass} background simulation PASS ===`);
if(process.exitCode)process.exit(process.exitCode);
