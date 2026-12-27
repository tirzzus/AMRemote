// 队列功能端到端测试
const ws = new globalThis.WebSocket('ws://127.0.0.1:8675/ws');
let stage = 0;
let token = '';

function send(obj) { ws.send(JSON.stringify(obj)); }

ws.onopen = () => send({ type: 'hello', token: '' });

ws.onmessage = (ev) => {
  const m = JSON.parse(ev.data);
  if (m.type === 'auth' && m.needPin && stage === 0) {
    stage = 1;
    send({ type: 'pair', pin: '511640', device: 'test' });
    return;
  }
  if (m.type === 'paired' && m.ok) {
    token = m.token;
    console.log('[1] 配对成功');
    setTimeout(() => { console.log('[2] 请求待播清单...'); send({ type: 'getqueue', kind: 'upnext' }); }, 500);
    return;
  }
  if (m.type === 'queue' && m.kind === 'upnext') {
    console.log('[3] 待播清单:', m.ok ? '成功' : '失败', '共', m.items.length, '首');
    if (m.items.length > 0) {
      console.log('    前3首:');
      m.items.slice(0, 3).forEach((t, i) => {
        console.log(`      ${i + 1}. ${t.Title} | ${t.Artist} | ${t.Album} | ${t.Duration}`);
      });
    }
    setTimeout(() => { console.log('[4] 请求历史记录...'); send({ type: 'getqueue', kind: 'history' }); }, 500);
    return;
  }
  if (m.type === 'queue' && m.kind === 'history') {
    console.log('[5] 历史记录:', m.ok ? '成功' : '失败', '共', m.items.length, '首');
    if (m.items.length > 0) {
      console.log('    前3首:');
      m.items.slice(0, 3).forEach((t, i) => {
        console.log(`      ${i + 1}. ${t.Title} | ${t.Artist} | ${t.Album} | ${t.Duration}`);
      });
    }
    console.log('[6] 测试完成');
    ws.close();
    process.exit(0);
  }
};

setTimeout(() => { console.log('超时'); process.exit(1); }, 20000);
