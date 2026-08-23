import assert from 'node:assert/strict';
import {
  JOB_RE, basename, jobFilename, parseJobFilename, validAttemptId, validJobIdentity,
  gateMatchesDownload, uniqueDownloadTarget, intakeNeedsRecovery
} from '../extension/transport-core.js';

let pass=0;
async function test(name,fn){try{await fn();console.log('PASS ',name);pass++;}catch(e){console.error('FAIL ',name,e);process.exitCode=1;}}
const rec={attemptId:'card-123',jobId:'job-1',status:'CLICKING',sourceUrl:null,chatIdentity:'https://chatgpt.com/c/abc'};
const gate={attemptId:'card-123',jobId:'job-1',at:1_000};

await test('strict protocol filename parses',()=>assert.equal(parseJobFilename('C:/Downloads/cla-job--job-1.aijob'),'job-1'));
await test('drifted filename does not parse',()=>assert.equal(parseJobFilename('cla-job--job-1 (1).aijob'),null));
await test('job identity requires exact basename',()=>assert.equal(validJobIdentity('job-1','x/cla-job--job-1.aijob'),true));
await test('job identity mismatch rejected',()=>assert.equal(validJobIdentity('job-1','cla-job--job-2.aijob'),false));
await test('attempt ids constrained',()=>{assert(validAttemptId('card-123'));assert(!validAttemptId('../x'));});
await test('arbitrary protocol-looking download without gate is ignored',()=>assert.equal(gateMatchesDownload({filename:'cla-job--job-1.aijob'},null,rec,2_000),false));
await test('wrong attempt cannot steal gate',()=>assert.equal(gateMatchesDownload({filename:'cla-job--job-1.aijob'},{...gate,attemptId:'other'},rec,2_000),false));
await test('expired click gate rejected',()=>assert.equal(gateMatchesDownload({filename:'cla-job--job-1.aijob'},gate,rec,20_000),false));
await test('exact filename binds active click gate',()=>assert.equal(gateMatchesDownload({filename:'cla-job--job-1.aijob'},gate,rec,2_000),true));
await test('known anchor URL can bind generic filename',()=>{const r={...rec,sourceUrl:'https://files.example/a'};assert.equal(gateMatchesDownload({filename:'download',url:'https://files.example/a'},gate,r,2_000),true);});
await test('ChatGPT referrer fallback only when DOM had no URL',()=>{assert.equal(gateMatchesDownload({filename:'download',referrer:'https://chatgpt.com/c/abc'},gate,rec,2_000),true);const r={...rec,sourceUrl:'https://files.example/a'};assert.equal(gateMatchesDownload({filename:'download',referrer:'https://chatgpt.com/c/abc'},gate,r,2_000),false);});
await test('non-ChatGPT generic download cannot bind',()=>assert.equal(gateMatchesDownload({filename:'download',referrer:'https://evil.example/'},gate,rec,2_000),false));
await test('download target preserves exact basename in unique id directory',()=>assert.equal(uniqueDownloadTarget(42,'job-1'),'ChatGPTLocalAgent/42/cla-job--job-1.aijob'));
await test('READY_TO_SUBMIT is recoverable',()=>assert.equal(intakeNeedsRecovery('READY_TO_SUBMIT'),true));
await test('SUBMITTED is terminal for intake recovery',()=>assert.equal(intakeNeedsRecovery('SUBMITTED'),false));
await test('job regex exact and bounded',()=>{assert(JOB_RE.test('cla-job--x.aijob'));assert(!JOB_RE.test('xxcla-job--x.aijob'));assert(!JOB_RE.test('cla-job--x.aijob.bak'));});

console.log(`=== ${pass} transport-core PASS ===`);
if(process.exitCode)process.exit(process.exitCode);
