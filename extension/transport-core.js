export const JOB_RE = /^cla-job--([A-Za-z0-9][A-Za-z0-9._-]{0,79})\.aijob$/;
export const ATTEMPT_RE = /^[A-Za-z0-9][A-Za-z0-9._-]{0,95}$/;
export const CLICK_GATE_MS = 10_000;
export const RETRY_BACKOFF_MS = 30_000;
export const ACTIVE_INTAKE_STATES = new Set([
  'DISCOVERED','CLICKING','DOWNLOADING','INTERRUPTED','RETRY_NEEDED','BLOCKED_DANGER','READY_TO_SUBMIT'
]);
export const TERMINAL_INTAKE_STATES = new Set(['SUBMITTED','ERROR']);

export function basename(path='') {
  return String(path).split(/[\\/]/).pop() || '';
}
export function jobFilename(jobId) { return `cla-job--${jobId}.aijob`; }
export function parseJobFilename(name) { return basename(name).match(JOB_RE)?.[1] || null; }
export function validAttemptId(value) { return typeof value === 'string' && ATTEMPT_RE.test(value); }
export function validJobIdentity(jobId, filename) {
  return typeof jobId === 'string' && jobFilename(jobId) === basename(filename) && JOB_RE.test(basename(filename));
}
export function chatIdentity(value) {
  try {
    const u = new URL(value);
    if (u.protocol !== 'https:' || (u.hostname !== 'chatgpt.com' && u.hostname !== 'chat.openai.com')) return null;
    return u.origin + u.pathname.replace(/\/$/, '');
  } catch { return null; }
}
export function isChatGptReferrer(value) { return chatIdentity(value) !== null; }
export function sameUrl(a,b) {
  if (!a || !b) return false;
  try { return new URL(a).href === new URL(b).href; } catch { return String(a) === String(b); }
}

// A browser download is never adopted merely because its basename looks like the protocol.
// It must be causally linked to a durable CLICKING attempt created by the content script.
export function gateMatchesDownload(item, gate, rec, now=Date.now()) {
  if (!gate || !rec || gate.attemptId !== rec.attemptId || gate.jobId !== rec.jobId) return false;
  if (!Number.isFinite(gate.at) || now - gate.at < 0 || now - gate.at > CLICK_GATE_MS) return false;
  if (rec.status !== 'CLICKING' && rec.status !== 'DOWNLOADING') return false;
  const exact = jobFilename(rec.jobId);
  if (basename(item?.filename) === exact) return true;
  if (rec.sourceUrl && (sameUrl(item?.url, rec.sourceUrl) || sameUrl(item?.finalUrl, rec.sourceUrl))) return true;
  // ChatGPT's file-card button can hide the signed URL from the DOM. In that case the
  // page referrer + serialized click gate provides the causal binding; worker validation
  // remains the authoritative payload boundary.
  return !rec.sourceUrl && !!rec.chatIdentity && chatIdentity(item?.referrer) === chatIdentity(rec.chatIdentity);
}
export function uniqueDownloadTarget(downloadId, jobId) {
  if (!Number.isInteger(downloadId) || downloadId < 0) throw new Error('invalid download id');
  return `ChatGPTLocalAgent/${downloadId}/${jobFilename(jobId)}`;
}
export function intakeNeedsRecovery(status) { return ACTIVE_INTAKE_STATES.has(status); }
