// node tools/test-posthub-download.cjs
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');

const messages = [];
const location = new URL('https://posthub.sws.siemens.com/index.html#/robots?env=TX');
const window = {chrome: {webview: {postMessage: data => messages.push(data)}}};
window.top = window;
class Xhr extends EventTarget {
  open() { this.headers = {}; }
  setRequestHeader(key, value) { this.headers[key] = value; }
  getResponseHeader() { return this.mime; }
  finish(mime, status = 200) {
    this.mime = mime;
    this.status = status;
    this.dispatchEvent(new Event('loadstart'));
    this.dispatchEvent(new Event('loadend'));
  }
}
vm.runInNewContext(fs.readFileSync(require.resolve('../PostHub/DownloadObserver.js'), 'utf8'),
  {window, location, document: {baseURI: location.href}, URL, XMLHttpRequest: Xhr});

const xhr = new Xhr();
function prepare(url, name, method = 'GET') {
  xhr.open(method, url);
  xhr.setRequestHeader('Type-Name', 'robotInfo');
  if (name) xhr.setRequestHeader('fileName', name);
}
prepare('/robots?page=2');
xhr.finish('application/json');
prepare('/search', 'Demo.zip');
xhr.finish('text/html', 403);
prepare('/file', 'Demo.png');
xhr.finish('image/png');
prepare('/file', 'Demo.zip', 'POST');
xhr.finish('application/json');
prepare('https://example.org/file', 'Demo.zip');
xhr.finish('application/zip');
prepare('/file', 'Demo.zip');
prepare('/robots?page=3'); // 同一 XHR 在 send 前改为翻页
xhr.finish('application/json');
assert.equal(messages.length, 0, '列表和预览请求不应触发下载或报错');

xhr.open('GET', '/file?version=1');
xhr.setRequestHeader('filename', 'Demo.ZIP');
xhr.setRequestHeader('type-name', 'robotInfo');
xhr.finish('application/zip');
prepare('/file', 'Demo.zip');
xhr.finish('text/html', 403);
prepare('/robots?page=4');
xhr.finish('application/json');
assert.deepEqual(messages.map(m => m.state), ['start', 'received', 'start', 'failed']);
assert.ok(messages.every(m => m.kind === 'robotDownload'));
assert.equal(messages.at(-1).status, 403);
console.log('PostHub download observer tests passed');
