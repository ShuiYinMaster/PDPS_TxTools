// 只观察站点已有的机器人 XHR。请求、响应及生成 Blob 的流程全部交给网页。
(() => {
  if (window !== window.top || location.origin !== 'https://posthub.sws.siemens.com') return;
  const proto = XMLHttpRequest.prototype;
  const {open, setRequestHeader} = proto;
  const files = new WeakMap();

  // 列表翻页也会带 robotInfo。先限定下载接口，每次 open 都清除上一次请求的标记。
  proto.open = function (method, url) {
    const result = open.apply(this, arguments);
    files.delete(this);
    if (String(method).toUpperCase() === 'GET' && /^#\/robots(?:[/?]|$)/i.test(location.hash)) {
      const target = new URL(url, document.baseURI);
      if (target.origin === location.origin && target.pathname === '/file') files.set(this, {});
    }
    return result;
  };

  proto.setRequestHeader = function (key, value) {
    const result = setRequestHeader.apply(this, arguments);
    const file = files.get(this);
    if (!file) return result;
    switch (String(key).toLowerCase()) {
      case 'type-name': file.robot = /^robotInfo$/i.test(String(value).trim()); break;
      case 'filename': file.zip = /\.zip$/i.test(String(value).trim()); break;
    }
    if (file.robot && file.zip && !file.listening) {
      file.listening = true;
      this.addEventListener('loadstart', () => {
        if (files.get(this) === file) observe(this);
      }, {once:true});
    }
    return result;
  };

  function observe(xhr) {
    const send = (state, loaded = 0, total = 0) =>
      window.chrome.webview.postMessage({kind: 'robotDownload', state, loaded, total, status: xhr.status});
    let last = 0;
    const progress = event => {
      const now = performance.now();
      if (now - last < 150) return;
      last = now;
      send('progress', event.loaded, event.lengthComputable ? event.total : 0);
    };
    send('start');
    xhr.addEventListener('progress', progress);
    xhr.addEventListener('loadend', () => {
      xhr.removeEventListener('progress', progress);
      if (xhr.status < 200 || xhr.status >= 300) send('failed');
      else if (/html|json/i.test(xhr.getResponseHeader('Content-Type') || '')) send('nonFile');
      else send('received');
    }, {once:true});
  }
})();
