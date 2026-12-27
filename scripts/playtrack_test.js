// 点播功能测试：跳到待播清单中的一首歌
const ws = new globalThis.WebSocket('ws://127.0.0.1:8675/ws');
let stage = 0;
let target = null;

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
    console.log('[1] 配对成功');
    setTimeout(() => send({ type: 'getqueue', kind: 'upnext' }), 300);
    return;
  }
  if (m.type === 'queue' && m.kind === 'upnext' && !target) {
    // 取第 3 首作为点播目标
    target = m.items[2];
    console.log('[2] 点播目标:', target.Title, '|', target.Artist);
    setTimeout(() => send({ type: 'playtrack', title: target.Title, artist: target.Artist }), 300);
    return;
  }
  if (m.type === 'playtrack_result') {
    console.log('[3] 点播结果:', m.ok ? '成功' : '失败');
    ws.close();
    process.exit(m.ok ? 0 : 1);
  }
};

setTimeout(() => { console.log('超时'); process.exit(1); }, 15000);
