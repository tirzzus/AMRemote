// 历史记录点播测试：配对 → 取历史记录 → 点播第 N 项 → 看结果
const URL = 'ws://127.0.0.1:8675/ws';
const PIN = process.argv[2] || '511640';
const TARGET = parseInt(process.argv[3] || '0', 10); // 历史记录第几项（0-based）

let ws = new WebSocket(URL);
let target = null;
let finished = false;

function done() { if (finished) return; finished = true; setTimeout(() => process.exit(0), 200); }

ws.onopen = () => ws.send(JSON.stringify({ type: 'hello', token: '' }));

ws.onmessage = (ev) => {
  const msg = JSON.parse(ev.data);

  switch (msg.type) {
    case 'auth':
      if (msg.needPin) ws.send(JSON.stringify({ type: 'pair', pin: PIN, device: 'NodeHistoryTest' }));
      break;
    case 'paired':
      if (msg.ok) {
        console.log('配对成功 → 请求历史记录');
        setTimeout(() => ws.send(JSON.stringify({ type: 'getqueue', kind: 'history' })), 300);
      } else { console.log('配对失败:', msg.error); done(); }
      break;
    case 'queue':
      if (msg.kind !== 'history') break;
      const items = msg.items || [];
      console.log(`历史记录: ${items.length} 项`);
      if (items.length === 0) { console.log('历史记录为空'); done(); return; }
      target = items[TARGET] || items[0];
      console.log(`点播目标[${TARGET}]:`, target.Title, '-', target.Artist);
      setTimeout(() => ws.send(JSON.stringify({ type: 'playtrack', title: target.Title, artist: target.Artist, kind: 'history' })), 200);
      break;
    case 'playtrack_result':
      console.log(`\n>>> playtrack_result: ok=${msg.ok}, error=${msg.error || '(无)'}`);
      done();
      break;
  }
};

ws.onerror = (e) => { console.log('WS error', e.message); done(); };
ws.onclose = () => { if (!finished) { console.log('连接关闭'); done(); } };
setTimeout(() => { console.log('超时(30s)'); done(); }, 30000);
