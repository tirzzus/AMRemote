// 诊断音量：连接 → 配对 → 读音量 → 写音量，观察后端日志枚举结果
const URL = 'ws://127.0.0.1:8675/ws';
const PIN = '511640';

let ws = new WebSocket(URL);
let paired = false;

ws.onopen = () => {
  console.log('connected, sending hello');
  ws.send(JSON.stringify({ type: 'hello', token: '' }));
};

ws.onmessage = (ev) => {
  const msg = JSON.parse(ev.data);
  if (msg.type === 'auth' && msg.needPin) {
    console.log('need pin, pairing...');
    ws.send(JSON.stringify({ type: 'pair', pin: PIN, device: 'Diag' }));
  } else if (msg.type === 'paired') {
    if (msg.ok) {
      paired = true;
      console.log('paired ok, token=', msg.token);
      // 读音量
      setTimeout(() => {
        console.log('sending volume 0.3');
        ws.send(JSON.stringify({ type: 'volume', level: 0.3 }));
      }, 500);
    } else {
      console.log('pair FAILED:', msg.error);
      process.exit(1);
    }
  } else if (msg.type === 'volume') {
    console.log('volume response: ok=', msg.ok, 'level=', msg.level);
    // 再写一个不同的值测试
    setTimeout(() => {
      console.log('sending volume 0.8');
      ws.send(JSON.stringify({ type: 'volume', level: 0.8 }));
    }, 500);
  } else if (msg.type === 'status') {
    console.log('status:', msg.running, msg.data ? msg.data.title : '');
  }
};

// 8 秒后退出
setTimeout(() => {
  console.log('done');
  process.exit(0);
}, 8000);
