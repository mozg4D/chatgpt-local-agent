(() => {
  const transitions = {
    IDLE: ['CLAIMED'], CLAIMED: ['ATTACHED', 'RELEASED'], ATTACHED: ['SUBMITTING', 'PROVED', 'RELEASED'],
    SUBMITTING: ['PROVED', 'RELEASED'], PROVED: ['DELIVERED'], RELEASED: ['CLAIMED'], DELIVERED: []
  };
  class DeliveryStateMachine {
    constructor(snapshot = null) {
      this.state = snapshot?.state || 'IDLE'; this.deliveryId = snapshot?.deliveryId || null;
      this.filename = snapshot?.filename || null; this.members = Array.isArray(snapshot?.members) ? [...snapshot.members] : [];
    }
    move(next) {
      if (!(transitions[this.state] || []).includes(next)) throw new Error(`invalid delivery transition ${this.state} -> ${next}`);
      this.state = next; return this.snapshot();
    }
    begin(deliveryId, filename, members) {
      if (this.state !== 'IDLE' && this.state !== 'RELEASED') throw new Error('delivery machine is already occupied');
      this.deliveryId = deliveryId; this.filename = filename; this.members = [...members]; return this.move('CLAIMED');
    }
    attached() { return this.move('ATTACHED'); }
    submitting() { return this.move('SUBMITTING'); }
    visibleProof() { if (this.state === 'ATTACHED' || this.state === 'SUBMITTING') return this.move('PROVED'); return this.snapshot(); }
    ack() { return this.move('DELIVERED'); }
    release() { if (this.state === 'CLAIMED' || this.state === 'ATTACHED' || this.state === 'SUBMITTING') return this.move('RELEASED'); return this.snapshot(); }
    recover(visibleProof, leaseExpired) {
      if (visibleProof && ['CLAIMED', 'ATTACHED', 'SUBMITTING'].includes(this.state)) return this.visibleProof();
      if (leaseExpired) return this.release();
      return this.snapshot();
    }
    snapshot() { return {state:this.state,deliveryId:this.deliveryId,filename:this.filename,members:[...this.members]}; }
  }
  window.__CLA_DELIVERY_STATE__ = {DeliveryStateMachine, transitions};
})();
