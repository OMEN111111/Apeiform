const protocolVersion = 1;
const webview = globalThis.chrome?.webview;
const pending = new Map();
export const desktopEvents = new EventTarget();

webview?.addEventListener('message', ({ data }) => {
  if (!data || data.version !== protocolVersion) return;
  if (typeof data.event === 'string') {
    desktopEvents.dispatchEvent(new CustomEvent(data.event, { detail: data }));
    return;
  }
  const request = pending.get(data.id);
  if (!request) return;
  pending.delete(data.id);
  clearTimeout(request.timeout);
  if (data.ok) {
    request.resolve(data.result);
  } else {
    const error = new Error(data.error?.message ?? 'Desktop request failed.');
    error.code = data.error?.code;
    request.reject(error);
  }
});

export function request(method, payload = null) {
  return sendRequest((id) => webview.postMessage({ version: protocolVersion, id, method, payload }), method === 'desktop.ready');
}

export function requestWithFiles(method, payload = null, files = []) {
  return sendRequest((id) => {
    if (typeof webview.postMessageWithAdditionalObjects !== 'function') {
      throw new Error('File drop bridge is unavailable.');
    }
    webview.postMessageWithAdditionalObjects({ version: protocolVersion, id, method, payload }, files);
  }, false);
}

function sendRequest(dispatch, withTimeout) {
  return new Promise((resolve, reject) => {
    if (!webview) {
      reject(new Error('The native Apeiform bridge is unavailable.'));
      return;
    }
    const id = crypto.randomUUID();
    const timeout = withTimeout ? setTimeout(() => {
      pending.delete(id);
      reject(new Error('The native desktop bridge did not respond.'));
    }, 10000) : null;
    pending.set(id, { resolve, reject, timeout });
    try {
      dispatch(id);
    } catch (error) {
      pending.delete(id);
      clearTimeout(timeout);
      reject(error);
    }
  });
}
