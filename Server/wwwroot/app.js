// AM Remote 前端逻辑：零依赖，WebSocket 实时推送 + 自动重连
(function () {
  'use strict';

  // ---------- 状态 ----------
  let ws = null;
  let token = localStorage.getItem('amremote_token') || '';
  let reconnectTimer = null;
  let lastStatus = null; // 最近一次状态快照
  let seekDragging = false;
  let curTitle = '', curArtist = '';
  let curVolume = 0.3; // 本地音量缓存（0~1）
  let queueKind = 'upnext'; // 当前队列标签：upnext / history

  // ---------- i18n ----------
  const I18N = {
    zh: {
      'connect_pc': '连接你的电脑',
      'pin_placeholder': '6 位配对码',
      'pair': '配对',
      'pair_failed': '配对失败',
      'pin_6': '请输入 6 位配对码',
      'conn_status': '连接状态',
      'queue': '待播清单',
      'disconnect': '断开连接',
      'not_running': 'Apple Music 未运行',
      'auto_start': '正在自动启动',
      'cover': '封面',
      'shuffle': '随机播放',
      'prev': '上一首',
      'play_pause': '播放/暂停',
      'next': '下一首',
      'repeat': '循环',
      'close': '关闭',
      'history': '历史记录',
      'loading': '加载中…',
      'no_history': '暂无历史记录',
      'empty_queue': '待播清单为空',
      'unknown_song': '未知歌曲',
      'played': '已播放',
      'cannot_play': '无法播放该曲目',
      'playing_track': '点播中…',
      'seek_to': '已跳转到 '
    },
    en: {
      'connect_pc': 'Connect to your PC',
      'pin_placeholder': '6-digit PIN',
      'pair': 'Pair',
      'pair_failed': 'Pairing failed',
      'pin_6': 'Please enter a 6-digit PIN',
      'conn_status': 'Connection status',
      'queue': 'Up Next',
      'disconnect': 'Disconnect',
      'not_running': 'Apple Music is not running',
      'auto_start': 'Starting automatically…',
      'cover': 'Cover',
      'shuffle': 'Shuffle',
      'prev': 'Previous',
      'play_pause': 'Play/Pause',
      'next': 'Next',
      'repeat': 'Repeat',
      'close': 'Close',
      'history': 'History',
      'loading': 'Loading…',
      'no_history': 'No history yet',
      'empty_queue': 'Queue is empty',
      'unknown_song': 'Unknown song',
      'played': 'Now playing',
      'cannot_play': 'Cannot play this track',
      'playing_track': 'Playing…',
      'seek_to': 'Jumped to '
    }
  };

  let currentLang = localStorage.getItem('amremote_lang') ||
    ((navigator.language || '').toLowerCase().startsWith('zh') ? 'zh' : 'en');

  function t(key) { return (I18N[currentLang] && I18N[currentLang][key]) || key; }

  function applyI18n() {
    document.querySelectorAll('[data-i18n]').forEach(el => {
      el.textContent = t(el.getAttribute('data-i18n'));
    });
    document.querySelectorAll('[data-i18n-ph]').forEach(el => {
      el.setAttribute('placeholder', t(el.getAttribute('data-i18n-ph')));
    });
    document.querySelectorAll('[data-i18n-title]').forEach(el => {
      el.setAttribute('title', t(el.getAttribute('data-i18n-title')));
    });
  }

  function setLang(lang) {
    currentLang = lang === 'zh' ? 'zh' : 'en';
    localStorage.setItem('amremote_lang', currentLang);
    applyI18n();
    renderStatus(lastStatus); // 重渲染当前状态以刷新动态文案
  }

  // DOM
  const $ = (id) => document.getElementById(id);
  const pairScreen = $('pairScreen');
  const mainScreen = $('mainScreen');
  const connDot = $('connDot');
  const notRunning = $('notRunning');
  const nowPlaying = $('nowPlaying');
  const cover = $('cover');
  const noCover = $('noCover');
  const titleEl = $('title');
  const artistEl = $('artist');
  const albumEl = $('album');
  const progressFill = $('progressFill');
  const progressThumb = $('progressThumb');
  const progressBar = $('progressBar');
  const curTimeEl = $('curTime');
  const durTimeEl = $('durTime');
  const toggleBtn = $('toggleBtn');
  const playIcon = $('playIcon');
  const pauseIcon = $('pauseIcon');
  const prevBtn = $('prevBtn');
  const nextBtn = $('nextBtn');
  const shuffleBtn = $('shuffleBtn');
  const repeatBtn = $('repeatBtn');
  const repeatOne = $('repeatOne');
  const volumeBar = $('volumeBar');
  const capNote = $('capNote');
  const pinInput = $('pinInput');
  const pairBtn = $('pairBtn');
  const pairError = $('pairError');
  const disconnectBtn = $('disconnectBtn');
  const queueBtn = $('queueBtn');
  const queuePanel = $('queuePanel');
  const queueCloseBtn = $('queueCloseBtn');
  const segUpNext = $('segUpNext');
  const segHistory = $('segHistory');
  const queueList = $('queueList');
  const queueNote = $('queueNote');

  // ---------- 工具 ----------
  function fmtTime(sec) {
    if (!sec || sec < 0 || !isFinite(sec)) return '0:00';
    sec = Math.floor(sec);
    const m = Math.floor(sec / 60), s = sec % 60;
    return m + ':' + (s < 10 ? '0' : '') + s;
  }

  function showScreen(which) {
    if (which === 'pair') { pairScreen.classList.remove('hidden'); mainScreen.classList.add('hidden'); }
    else { pairScreen.classList.add('hidden'); mainScreen.classList.remove('hidden'); }
  }

  // 连接状态用图标语言：ok=绿点，loading=呼吸灰点，bad=红点
  function setConn(state) {
    connDot.className = 'dot ' + (state === 'ok' ? 'ok' : state === 'bad' ? 'bad' : 'loading');
  }

  // ---------- 进度时钟插值 ----------
  // 播放中，服务端每 ~1s 推送一次进度。前端用本地时钟在两个锚点间插值，
  // 让进度条/滑块平滑前进，而不是一跳一跳。
  let clockAnchor = null; // { posSec, atMs, playing }
  let clockTimer = null;

  function ensureClock() {
    if (!clockTimer) clockTimer = setInterval(tickClock, 200);
  }
  function tickClock() {
    if (!clockAnchor || !clockAnchor.playing || seekDragging || !lastStatus) return;
    const dur = lastStatus.DurationSec;
    if (!dur || dur <= 0) return;
    const elapsed = (Date.now() - clockAnchor.atMs) / 1000;
    let pos = clockAnchor.posSec + elapsed;
    if (pos > dur) pos = dur;
    renderProgress(pos, dur, false);
  }
  // 渲染进度条 + 滑块 + 时间（纯本地，不发包）
  function renderProgress(posSec, durSec, updateAnchor) {
    const frac = durSec > 0 ? posSec / durSec : 0;
    const pct = Math.min(100, Math.max(0, frac * 100));
    progressFill.style.width = pct + '%';
    progressThumb.style.left = pct + '%';
    curTimeEl.textContent = fmtTime(posSec);
    durTimeEl.textContent = fmtTime(durSec);
    if (updateAnchor) {
      clockAnchor = { posSec: posSec, atMs: Date.now(), playing: lastStatus && lastStatus.Status === 'playing' };
    }
  }

  // ---------- WebSocket ----------
  function wsUrl() {
    const proto = location.protocol === 'https:' ? 'wss://' : 'ws://';
    return proto + location.host + '/ws';
  }

  function connect() {
    if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
    setConn('loading');
    ws = new WebSocket(wsUrl());

    ws.onopen = () => {
      setConn('loading');
      send({ type: 'hello', token: token });
      startHeartbeat();
    };

    ws.onmessage = (ev) => {
      lastMsgAt = Date.now();
      let msg;
      try { msg = JSON.parse(ev.data); } catch { return; }
      handleMessage(msg);
    };

    ws.onclose = () => {
      stopHeartbeat();
      setConn('bad');
      scheduleReconnect();
    };
    ws.onerror = () => { try { ws.close(); } catch (e) {} };
  }

  function scheduleReconnect() {
    if (reconnectTimer) return;
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      connect();
    }, 2000);
  }

  // ---------- 心跳保活 ----------
  // 每 10 秒发一次 ping，服务端回 pong；若 30 秒无任何消息（含 pong），
  // 判定为半开连接，主动断开重连，避免静默断连导致状态卡死。
  let heartbeatTimer = null;
  let lastMsgAt = Date.now();

  function startHeartbeat() {
    if (heartbeatTimer) clearInterval(heartbeatTimer);
    lastMsgAt = Date.now();
    heartbeatTimer = setInterval(() => {
      if (ws && ws.readyState === WebSocket.OPEN) {
        send({ type: 'ping' });
        // 超时检测：30 秒没收到任何消息就重连
        if (Date.now() - lastMsgAt > 30000) {
          try { ws.close(); } catch (e) {}
          connect();
        }
      }
    }, 10000);
  }
  function stopHeartbeat() {
    if (heartbeatTimer) { clearInterval(heartbeatTimer); heartbeatTimer = null; }
  }

  function send(obj) {
    if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(obj));
  }

  // ---------- 消息处理 ----------
  function handleMessage(msg) {
    switch (msg.type) {
      case 'auth':
        if (msg.ok) {
          setConn('ok');
          showScreen('main');
        } else if (msg.needPin) {
          showScreen('pair');
          setConn('loading');
        }
        break;

      case 'paired':
        if (msg.ok) {
          token = msg.token;
          localStorage.setItem('amremote_token', token);
          setConn('ok');
          showScreen('main');
        } else {
          pairError.textContent = msg.error || t('pair_failed');
          pairError.classList.remove('hidden');
        }
        break;

      case 'status':
        if (msg.running === false) {
          lastStatus = null;
          clockAnchor = null;
          notRunning.classList.remove('hidden');
          nowPlaying.classList.add('hidden');
        } else if (msg.data) {
          lastStatus = msg.data;
          notRunning.classList.add('hidden');
          nowPlaying.classList.remove('hidden');
          renderStatus(msg.data);
        }
        break;

      case 'control_result':
        if (msg.ok === false && msg.error) {
          capNote.textContent = msg.error;
        }
        if (msg.data) renderStatus(msg.data);
        break;

      case 'volume':
        // 拖动过程中忽略后端回读（避免系统音量滞后导致的滑块回弹跳动），
        // 松手后（volumeDragging=false）才接受后端回读，保持最终一致。
        if (!volumeDragging && typeof msg.level === 'number') {
          curVolume = msg.level;
          volumeBar.value = Math.round(msg.level * 100);
        }
        break;

      case 'queue':
        renderQueue(msg.kind, msg.items);
        break;

      case 'playtrack_result':
        if (msg.ok) {
          capNote.textContent = t('played');
          // 跳播后刷新队列（当前项高亮会变化）
          requestQueue(queueKind);
        } else {
          capNote.textContent = msg.error || t('cannot_play');
        }
        setTimeout(() => { capNote.textContent = ''; }, 2500);
        break;
    }
  }

  // ---------- 渲染 ----------
  function renderStatus(s) {
    if (curTitle !== s.Title || curArtist !== s.Artist) {
      curTitle = s.Title; curArtist = s.Artist;
      loadCover(s.Title, s.Artist);
    }
    titleEl.textContent = s.Title || t('unknown_song');
    artistEl.textContent = s.Artist || '';
    if (s.Album) { albumEl.textContent = s.Album; albumEl.classList.remove('hidden'); }
    else albumEl.classList.add('hidden');

    // 播放状态 -> 图标
    const playing = s.Status === 'playing';
    playIcon.style.display = playing ? 'none' : '';
    pauseIcon.style.display = playing ? '' : 'none';

    // 进度（拖动中不覆盖本地拖动值）
    if (!seekDragging && s.DurationSec > 0) {
      renderProgress(s.PositionSec, s.DurationSec, true);
    }

    // 能力按钮
    prevBtn.disabled = !s.CanPrevious;
    nextBtn.disabled = !s.CanNext;

    // 随机/循环状态
    updateShuffleRepeat(s);

    capNote.textContent = '';
  }

  // 随机/循环按钮状态（精确复刻 Apple Music 三态）
  function updateShuffleRepeat(s) {
    // 随机：开=红色高亮，关=灰
    if (s.ShuffleActive === true) shuffleBtn.classList.add('active');
    else shuffleBtn.classList.remove('active');

    // 循环三态：不重复=灰 / 全部重复=红 / 重复一首=红+数字1
    const mode = s.RepeatMode || '';
    const isOne = mode === '重复播放一首' || mode === 'repeat-one' || mode === '单曲循环' || mode === '重复一首';
    const isAll = mode === '全部重复播放' || mode === 'repeat-all' || mode === '列表循环' || mode === '全部重复';
    const active = isOne || isAll;
    if (active) repeatBtn.classList.add('active');
    else repeatBtn.classList.remove('active');
    // 单曲循环显示数字 "1"
    if (isOne) repeatOne.classList.remove('hidden');
    else repeatOne.classList.add('hidden');
  }

  function loadCover(title, artist) {
    if (!title) { showNoCover(); return; }
    const url = '/cover?title=' + encodeURIComponent(title) + '&artist=' + encodeURIComponent(artist);
    cover.onerror = showNoCover;
    cover.onload = () => { cover.classList.remove('hidden'); noCover.classList.add('hidden'); };
    cover.src = url;
  }
  function showNoCover() {
    cover.classList.add('hidden');
    noCover.classList.remove('hidden');
  }

  // ---------- 控制动作 ----------
  function doControl(action, extra) {
    if (!lastStatus) return;
    const msg = { type: 'control', action: action, title: lastStatus.Title };
    if (extra) Object.assign(msg, extra);
    send(msg);
  }

  toggleBtn.addEventListener('click', () => doControl('toggle'));
  prevBtn.addEventListener('click', () => doControl('previous'));
  nextBtn.addEventListener('click', () => doControl('next'));
  shuffleBtn.addEventListener('click', () => doControl('shuffle'));
  repeatBtn.addEventListener('click', () => doControl('repeat'));

  // ---------- 进度条拖动（隆起滑块，松手才 seek） ----------
  function seekFromClientX(clientX) {
    const r = progressBar.getBoundingClientRect();
    const frac = Math.min(1, Math.max(0, (clientX - r.left) / r.width));
    return frac * lastStatus.DurationSec;
  }

  progressBar.addEventListener('pointerdown', (e) => {
    if (!lastStatus || lastStatus.DurationSec <= 0) return;
    seekDragging = true;
    progressBar.classList.add('dragging');
    progressBar.setPointerCapture(e.pointerId);
    let target = seekFromClientX(e.clientX);

    const update = (ev) => {
      target = seekFromClientX(ev.clientX);
      renderProgress(target, lastStatus.DurationSec, false);
    };
    const finish = (ev) => {
      seekDragging = false;
      progressBar.classList.remove('dragging');
      progressBar.releasePointerCapture(e.pointerId);
      progressBar.removeEventListener('pointermove', update);
      progressBar.removeEventListener('pointerup', finish);
      progressBar.removeEventListener('pointercancel', finish);
      renderProgress(target, lastStatus.DurationSec, true);
      doControl('seek', { position: target });
      capNote.textContent = t('seek_to') + fmtTime(target);
      setTimeout(() => { capNote.textContent = ''; }, 1500);
    };
    progressBar.addEventListener('pointermove', update);
    progressBar.addEventListener('pointerup', finish);
    progressBar.addEventListener('pointercancel', finish);
    update(e);
  });

  // ---------- 音量 ----------
  // 拖动时实时下发（不防抖），本地立即渲染，拖动中忽略后端回读避免"回弹"
  let volumeDragging = false;
  let volumeDragTimer = null;
  volumeBar.addEventListener('input', () => {
    const level = volumeBar.value / 100;
    curVolume = level;
    volumeDragging = true;
    if (volumeDragTimer) clearTimeout(volumeDragTimer);
    volumeDragTimer = setTimeout(() => { volumeDragging = false; }, 200);
    send({ type: 'volume', level: level });
  });

  // ---------- 配对 ----------
  pairBtn.addEventListener('click', () => {
    const pin = pinInput.value.trim();
    if (pin.length !== 6) { pairError.textContent = t('pin_6'); pairError.classList.remove('hidden'); return; }
    pairError.classList.add('hidden');
    send({ type: 'pair', pin: pin, device: 'iPhone' });
  });
  pinInput.addEventListener('input', () => {
    if (pinInput.value.length === 6) pairBtn.click();
  });

  // 断开（清除 token）
  disconnectBtn.addEventListener('click', () => {
    localStorage.removeItem('amremote_token');
    token = '';
    if (ws) { try { ws.close(); } catch (e) {} }
    showScreen('pair');
  });

  // ---------- 队列面板 ----------
  function requestQueue(kind) {
    queueKind = kind === 'history' ? 'history' : 'upnext';
    // 更新分段控件高亮
    if (queueKind === 'history') {
      segHistory.classList.add('active');
      segUpNext.classList.remove('active');
    } else {
      segUpNext.classList.add('active');
      segHistory.classList.remove('active');
    }
    queueList.innerHTML = '';
    queueNote.classList.remove('hidden');
    queueNote.textContent = t('loading');
    send({ type: 'getqueue', kind: queueKind });
  }

  function renderQueue(kind, items) {
    if (kind !== queueKind) return; // 忽略过期响应
    queueList.innerHTML = '';
    queueNote.classList.add('hidden');

    if (!items || items.length === 0) {
      queueNote.classList.remove('hidden');
      queueNote.textContent = kind === 'history' ? t('no_history') : t('empty_queue');
      return;
    }

    const frag = document.createDocumentFragment();
    items.forEach((t, i) => {
      const item = document.createElement('div');
      item.className = 'queue-item';
      // 当前播放项高亮
      if (lastStatus && t.Title === lastStatus.Title && t.Artist === lastStatus.Artist) {
        item.classList.add('playing');
      }

      const num = document.createElement('div');
      num.className = 'qi-num';
      num.textContent = (i + 1);

      const info = document.createElement('div');
      info.className = 'qi-info';
      const title = document.createElement('div');
      title.className = 'qi-title';
      title.textContent = t.Title || '';
      const artist = document.createElement('div');
      artist.className = 'qi-artist';
      artist.textContent = (t.Artist ? t.Artist : '') + (t.Album ? ' — ' + t.Album : '');
      info.appendChild(title);
      info.appendChild(artist);

      const dur = document.createElement('div');
      dur.className = 'qi-dur';
      dur.textContent = t.Duration || '';

      item.appendChild(num);
      item.appendChild(info);
      item.appendChild(dur);

      item.addEventListener('click', () => {
        // 带上当前所在标签（upnext/history），服务端可优先在该标签查找
        send({ type: 'playtrack', title: t.Title, artist: t.Artist, kind: queueKind });
        // 视觉反馈：立即高亮该项 + 提示点播中
        Array.from(queueList.children).forEach(c => c.classList.remove('playing'));
        item.classList.add('playing');
        capNote.textContent = t('playing_track');
      });

      frag.appendChild(item);
    });
    queueList.appendChild(frag);
  }

  // 打开队列面板（默认待播清单）
  queueBtn.addEventListener('click', () => {
    queuePanel.classList.remove('hidden');
    requestQueue('upnext');
  });

  queueCloseBtn.addEventListener('click', () => {
    queuePanel.classList.add('hidden');
  });

  segUpNext.addEventListener('click', () => requestQueue('upnext'));
  segHistory.addEventListener('click', () => requestQueue('history'));

  // ---------- 初始化 ----------
  applyI18n();
  // 语言切换按钮（若存在）
  const langBtn = $('langBtn');
  if (langBtn) {
    langBtn.textContent = currentLang === 'zh' ? 'EN' : '中';
    langBtn.addEventListener('click', () => {
      setLang(currentLang === 'zh' ? 'en' : 'zh');
      langBtn.textContent = currentLang === 'zh' ? 'EN' : '中';
    });
  }
  volumeBar.value = Math.round(curVolume * 100);
  ensureClock();
  connect();

  // 页面重新可见时，若断线则重连（锁屏切回自动重连）
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) {
      if (!ws || ws.readyState === WebSocket.CLOSED) connect();
    }
  });
})();
