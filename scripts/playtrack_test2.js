// 点播诊断测试：配对 → 取待播清单 → 点播第 N 项 → 等待结果
const URL = 'ws://127.0.0.1:8675/ws';
const PIN = process.argv[2] || '511640';
const TARGET = parseInt(process.argv[3] || '1', 10); // 点播第几项（1-based，0=当前播放）

let ws = new WebSocket(URL);
let token = null;
let authed = false;
let queue = null;
let target = null;
let finished = false;

function done() {
  if (finished) return;
  finished = true;
  setTimeout(() => process.exit(0), 200);
}

ws.onopen = () => {
  ws.send(JSON.stringify({ type: 'hello', token: '' }));
};

ws.onmessage = (ev) => {
  const msg = JSON.parse(ev.data);
  console.log('<<', JSON.stringify(msg).slice(0, 200));

  switch (msg.type) {
    case 'auth':
      if (msg.needPin) ws.send(JSON.stringify({ type: 'pair', pin: PIN, device: 'NodePlayTest' }));
      break;
    case 'paired':
      if (msg.ok) {
        token = msg.token;
        authed = true;
        console.log('配对成功 → 请求待播清单');
        setTimeout(() => ws.send(JSON.stringify({ type: 'getqueue', kind: 'upnext' })), 300);
      } else {
        console.log('配对失败:', msg.error); done();
      }
      break;
    case 'queue':
      if (msg.kind === 'upnext') {
        queue = msg.items || [];
        console.log(`待播清单: ${queue.length} 项`);
        if (queue.length === 0) { console.log('清单为空'); done(); return; }
        target = queue[TARGET] || queue[0];
        console.log(`点播目标[${TARGET}]:`, target.Title, '-', target.Artist);
        setTimeout(() => ws.send(JSON.stringify({ type: 'playtrack', title: target.Title, artist: target.Artist })), 200);
      }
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
