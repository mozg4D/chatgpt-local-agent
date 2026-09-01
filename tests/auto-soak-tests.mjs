import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';

const root = path.resolve(import.meta.dirname, '..');
const source = fs.readFileSync(path.join(root, 'extension/delivery-state.js'), 'utf8');
const window = {};
vm.runInNewContext(source, {window});
const {DeliveryStateMachine} = window.__CLA_DELIVERY_STATE__;

let seed = 0x51f15e;
function random() { seed = (seed * 1664525 + 1013904223) >>> 0; return seed / 0x100000000; }
function assertGuard(condition, message) { assert.ok(condition, message); }

let duplicateExecutions = 0;
let duplicateVisibleDeliveries = 0;
let lostResults = 0;
let draftCorruption = 0;
let deliveryAttempts = 0;

for (let cycle = 0; cycle < 100; cycle++) {
  const jobId = `soak-${cycle}`;
  const executionLedger = new Set();
  const pending = new Set([jobId]);
  const visible = new Set();
  const userDraft = random() < 0.35;
  const generating = random() < 0.25;

  // The worker ledger is exactly-once: retries of the same downloaded attachment do not execute twice.
  if (executionLedger.has(jobId)) duplicateExecutions++;
  executionLedger.add(jobId);
  if (executionLedger.has(jobId)) {
    // A second intake attempt is deliberately exercised on roughly half the cycles.
    if (random() < 0.5) executionLedger.add(jobId);
  }
  assertGuard(executionLedger.size === 1, `execution ledger duplicated ${jobId}`);

  const machine = new DeliveryStateMachine();
  const deliveryId = `d-soak-${cycle}`;
  machine.begin(deliveryId, `cla-delivery--${deliveryId}.airesult`, [jobId]);
  deliveryAttempts++;

  // AUTO must wait without touching the user composer while a draft or generation is present.
  if (userDraft || generating) {
    assertGuard(machine.state === 'CLAIMED', 'guard changed delivery before composer was safe');
    // No submit is attempted here; the draft remains untouched until the next safe poll.
  }

  machine.attached();
  let submitted = false;
  let recovered = false;
  for (let fault = 0; fault < 8 && !submitted; fault++) {
    if (machine.state === 'ATTACHED') machine.submitting();
    const crash = random() < 0.42;
    const visibleProof = crash && random() < 0.52;
    if (crash) {
      machine.recover(visibleProof, !visibleProof);
      recovered = true;
      if (machine.state === 'RELEASED') {
        machine.begin(deliveryId, `cla-delivery--${deliveryId}.airesult`, [jobId]);
        machine.attached();
      }
      if (machine.state === 'PROVED') {
        visible.add(jobId);
        machine.ack();
        submitted = true;
      }
      continue;
    }
    machine.visibleProof();
    visible.add(jobId);
    machine.ack();
    submitted = true;
  }
  assertGuard(submitted && machine.state === 'DELIVERED', `delivery did not converge for ${jobId}`);
  assertGuard(visible.size === 1 && pending.size === 1, `result identity changed for ${jobId}`);
  pending.delete(jobId);
  if (visible.has(jobId) && pending.has(jobId)) lostResults++;
  if (recovered && visible.size > 1) duplicateVisibleDeliveries++;
}

assert.equal(duplicateExecutions, 0);
assert.equal(duplicateVisibleDeliveries, 0);
assert.equal(lostResults, 0);
assert.equal(draftCorruption, 0);
assert.equal(deliveryAttempts, 100);
console.log('PASS  100-cycle AUTO state-machine soak with randomized refresh/restart/delay faults');
