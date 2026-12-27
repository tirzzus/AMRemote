// AMRemote 端到端自测：模拟 iPhone 前端行为，验证服务端各控制链路
const URL = 'ws://127.0.0.1:8675/ws';
const PIN = '511640';

let ws = new WebSocket(URL);
let step = 0;
let token = null;
let lastStatus = null;
let lastVolume = null;
let received = [];
const results = [];

function log(label, ok, detail) {
  results.push({ label, ok, detail });
  console.log(`${ok ? '✅' : '❌'} ${label}${detail ? ' — ' + detail : ''}`);
}

ws.onopen = () => {
  console.log('[1] WebSocket 已连接，发送 hello（无 token）');
  ws.send(JSON.stringify({ type: 'hello', token: '' }));
};

ws.onmessage = (ev) => {
  const msg = JSON.parse(ev.data);
  received.push(msg);
  handle(msg);
};

function handle(msg) {
  switch (msg.type) {
    case 'auth':
      if (msg.needPin) {
        log('配对：服务端要求 PIN', true, '');
        ws.send(JSON.stringify({ type: 'pair', pin: PIN, device: 'NodeTest' }));
      } else if (msg.ok) {
        log('认证：token 免 PIN 成功', true, '');
      }
      break;

    case 'paired':
      if (msg.ok) {
        token = msg.token;
        log('配对成功，获得 token', true, msg.token);
        // 配对后应紧跟 status + volume
        setTimeout(() => {
          const hasStatus = received.some(m => m.type === 'status');
          const hasVol = received.some(m => m.type === 'volume');
          log('配对后收到 status 推送', hasStatus, '');
          log('配对后收到 volume 推送（旋钮初始值）', hasVol, hasVol ? `level=${received.find(m=>m.type==='volume').level}` : '');
          // 发起控制测试
          setTimeout(runControls, 500);
        }, 300);
      } else {
        log('配对失败', false, msg.error);
        process.exit(1);
      }
      break;

    case 'status':
      if (msg.running === false) {
        log('状态：Apple Music 未运行', true, '(跳过控制测试)');
        process.exit(0);
      } else if (msg.data) {
        lastStatus = msg.data;
        if (step === 0) {
          step = 1;
          log('状态快照字段完整', 
            msg.data.Title !== undefined && msg.data.DurationSec !== undefined && msg.data.PositionSec !== undefined,
            `Title="${msg.data.Title}" Dur=${msg.data.DurationSec}s Pos=${msg.data.PositionSec}s Status=${msg.data.Status}`);
        }
      }
      break;

    case 'volume':
      lastVolume = msg.level;
      break;

    case 'control_result':
      log(`控制 ${msg.action}`, msg.ok === true, msg.ok === false ? (msg.error || '失败') : '返回真实状态');
      if (msg.data) lastStatus = msg.data;
      break;
  }
}

function runControls() {
  if (!lastStatus) {
    log('无状态，无法控制测试', false, 'Apple Music 可能未运行');
    process.exit(0);
  }
  const dur = lastStatus.DurationSec;
  if (!dur || dur <= 0) {
    log('无时长信息，跳过 seek 测试', true, '');
  } else {
    // seek 到 60% 位置
    const target = dur * 0.6;
    console.log(`\n[2] seek 测试：跳到 ${target.toFixed(1)}s (60%)`);
    ws.send(JSON.stringify({ type: 'control', action: 'seek', position: target, title: lastStatus.Title }));
    setTimeout(() => {
      // 验证 seek 后位置接近 target
      const after = received.filter(m => m.type === 'control_result' && m.action === 'seek').pop();
      if (after && after.data) {
        const diff = Math.abs(after.data.PositionSec - target);
        log('seek 后位置验证', diff < 5, `期望=${target.toFixed(1)}s 实际=${after.data.PositionSec.toFixed(1)}s 偏差=${diff.toFixed(1)}s`);
      }
      runToggle();
    }, 1500);
    return;
  }
  runToggle();
}

function runToggle() {
  console.log('\n[3] toggle 播放/暂停测试');
  ws.send(JSON.stringify({ type: 'control', action: 'toggle', title: lastStatus.Title }));
  setTimeout(() => {
    // 验证 toggle 有返回
    const t = received.filter(m => m.type === 'control_result' && m.action === 'toggle').pop();
    log('toggle 有结果返回', !!t, '');
    runShuffleRepeat();
  }, 1200);
}

function runShuffleRepeat() {
  console.log('\n[4] shuffle / repeat 测试');
  ws.send(JSON.stringify({ type: 'control', action: 'shuffle', title: lastStatus.Title }));
  setTimeout(() => {
    const s = received.filter(m => m.type === 'control_result' && m.action === 'shuffle').pop();
    log('shuffle 返回（含 ShuffleActive 字段）', !!s && s.data && s.data.ShuffleActive !== undefined,
      s && s.data ? `ShuffleActive=${s.data.ShuffleActive}` : '');
    
    ws.send(JSON.stringify({ type: 'control', action: 'repeat', title: lastStatus.Title }));
    setTimeout(() => {
      const r = received.filter(m => m.type === 'control_result' && m.action === 'repeat').pop();
      log('repeat 返回（含 RepeatMode 字段）', !!r && r.data && r.data.RepeatMode !== undefined,
        r && r.data ? `RepeatMode=${r.data.RepeatMode}` : '');
      runVolume();
    }, 1200);
  }, 1200);
}

function runVolume() {
  console.log('\n[5] volume 音量测试');
  ws.send(JSON.stringify({ type: 'volume', level: 0.45 }));
  setTimeout(() => {
    const v = received.filter(m => m.type === 'volume').pop();
    log('volume 设置后回读', !!v && Math.abs(v.level - 0.45) < 0.03, v ? `level=${v.level.toFixed(3)}` : '');
    finish();
  }, 800);
}

function finish() {
  console.log('\n========== 测试完成 ==========');
  const fails = results.filter(r => !r.ok);
  console.log(`总计 ${results.length} 项，失败 ${fails.length} 项`);
  if (fails.length) {
    fails.forEach(f => console.log(`  ❌ ${f.label}: ${f.detail}`));
  }
  ws.close();
  process.exit(fails.length ? 1 : 0);
}

ws.onerror = (e) => {
  log('WebSocket 错误', false, e.message || '');
  process.exit(1);
};

setTimeout(() => {
  log('测试超时（30s）', false, '可能 Apple Music 未运行或服务异常');
  ws.close();
  process.exit(1);
}, 30000);
