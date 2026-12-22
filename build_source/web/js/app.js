    /* =========================================================================
       HX STUDIO 6.1 · FRONTEND BRIDGE, STATE STORE & RENDER ENGINE
       Strictly compliant with UI_SPEC_FOR_FRONTEND_AI.md
       ========================================================================= */
    (function () {
      'use strict';

      const bootTimestamp = performance.now();
      const hasHost = !!(window.chrome && window.chrome.webview);
      let motionPaused = false;
      let receivedAnyEvt = false;
      let cmdSeq = 0;
      const pendingCmds = new Map();

      // Animation lifecycle flags (Section 7 requirement)
      let isPageHidden = document.visibilityState === 'hidden';
      let isWindowMinimized = false;
      let isPerfLow = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
      /* 用户手动点过「低功耗」就尊重其选择，自动恢复不再覆盖 */
      let perfLowManual = false;

      /* 去网页感：拦掉浏览器特有的交互。
         WebView2 层已经关了右键菜单/开发者工具/快捷缩放，
         这里再挡一层页面内的默认行为，避免出现「像网页」的破绽。 */
      (function killBrowserFeel() {
        // 右键菜单（自定义菜单不受影响，只有浏览器默认菜单会被拦）
        document.addEventListener('contextmenu', function (e) { e.preventDefault(); });
        // 拖拽图片/链接/文字，防止拖出浏览器行为
        document.addEventListener('dragstart', function (e) { e.preventDefault(); });
        // 常用浏览器快捷键
        document.addEventListener('keydown', function (e) {
          if (!e.ctrlKey && !e.metaKey) return;
          const k = (e.key || '').toLowerCase();
          if (k === 's' || k === 'p' || k === 'u' || k === 'f' || k === 'o') {
            e.preventDefault();
          }
        });
      })();
      if (isPerfLow) {
        document.body.classList.add('perf-low');
      }

      // Application Reactive State (Zero hardcoded hardware values)
      const state = {
        currentPage: 'device',
        theme: 'light',
        safetyCoverOpen: false,
        selectedUnlockCard: '90HX',
        forty: null, querying40: false, writing40: false,
        selectedUnlockChannel: 'A',
        selectedSpoofSlot: 0,
        selectedSpoofTarget: '',
        logsFilterLevel: 'all',
        logsSearchKeyword: '',
        logsAutoScroll: true,
        logsList: [],
        filteredLogs: [],   // 当前筛选后的日志（渲染与「复制当前筛选」共用同一份）
        pendingConfirm: null,

        // Section 5 Data Contracts + 3-state tracking ('loading' | 'ready' | 'error')
        deviceStatus: 'loading',
        deviceError: null,
        deviceSnapshot: null,
        gpuList: [],

        unlockStatus: 'loading',
        unlockError: null,
        unlockState: null,

        spoofStatus: 'loading',
        spoofError: null,
        spoofModels: null,
        spoofState: null,

        powerStatus: 'loading',
        powerError: null,
        powerState: null,

        dlssStatus: 'loading',
        dlssError: null,
        dlssState: null,

        overlayStatus: 'loading',
        overlayError: null,
        overlayState: null,

        dualStatus: 'loading',
        dualError: null,
        dualState: null,

        maintenanceStatus: 'loading',
        maintenanceError: null,
        snapshots: null,

        logsStatus: 'ready',
        logsError: null,

        updateState: null,

        /* settings.state 原样缓存：事件可能早于用户打开更新页到达，
           切页时要用它重新填一次下载源下拉，不能只依赖一次性写入。 */
        settingsState: null
      };

      const ERROR_CODE_LABELS = {
        NO_ADMIN: '缺少管理员权限',
        GPU_NOT_FOUND: '未检测到目标显卡',
        DRIVER_REJECT: '驱动程序拒绝该操作',
        BUSY: '同类操作正在执行中',
        FILE_NOT_FOUND: '未找到所需的工具文件',
        VALIDATION_FAILED: '参数未通过校验',
        TIMEOUT: '命令超时未响应',
        FILE_LOCKED: '目标文件被占用或锁定',
        NETWORK: '网络连接失败或镜像不可达',
        CHECKSUM_MISMATCH: 'SHA-256 校验和不匹配',
        NEED_REBOOT: '操作已提交，需重启系统生效',
        NOT_SUPPORTED: '当前硬件或系统不支持该功能',
        INTERNAL: '宿主内部执行异常'
      };

      function escapeHtml(str) {
        if (str === null || str === undefined) return '';
        return String(str)
          .replace(/&/g, '&amp;')
          .replace(/</g, '&lt;')
          .replace(/>/g, '&gt;')
          .replace(/"/g, '&quot;')
          .replace(/'/g, '&#39;');
      }

      function valOrUnknown(val, suffix) {
        if (val === undefined || val === null || val === '') return '—';
        return String(val) + (suffix || '');
      }

      /* 3D 模型上的字位很窄：伪装后型号名可能变成
         "NVIDIA GeForce RTX 3080" 这种长串，必须压缩后再放上去 */
      function shortModelName(raw) {
        let s = String(raw === undefined || raw === null ? '' : raw).trim();
        if (!s) return 'GPU';
        s = s.replace(/^NVIDIA\s+/i, '')
             .replace(/^GeForce\s+/i, '')
             .replace(/^Tesla\s+/i, '')
             .replace(/^Quadro\s+/i, '');
        if (s.length > 15) s = s.slice(0, 14) + '…';
        return s;
      }

      /* 中间风扇只放数字：'CMP 90HX' → '90'，'RTX 3080' → '3080' */
      function digitsOnly(raw) {
        const m = String(raw === undefined || raw === null ? '' : raw).match(/\d+/);
        return m ? m[0] : '--';
      }

      function showToast(text, level) {
        const stack = document.getElementById('toastStack');
        if (!stack) return;
        const item = document.createElement('div');
        item.className = 'toast-item';
        let dotVar = 'var(--accent)';
        if (level === 'error' || level === 'danger') dotVar = 'var(--danger)';
        else if (level === 'warn' || level === 'warning') dotVar = 'var(--warning)';
        else if (level === 'success') dotVar = 'var(--success)';

        const dot = document.createElement('span');
        dot.style.cssText = 'width:8px;height:8px;border-radius:50%;flex-shrink:0;background:' + dotVar + ';';
        const span = document.createElement('span');
        span.textContent = text;

        item.appendChild(dot);
        item.appendChild(span);
        stack.appendChild(item);

        setTimeout(() => {
          item.style.opacity = '0';
          item.style.transition = 'opacity 180ms cubic-bezier(0.2, 0.8, 0.2, 1)';
          setTimeout(() => item.remove(), 180);
        }, 3000);
      }

      /* 错误横幅的收起计时器：同一个容器只允许挂一个，否则重试几次会叠出多个定时器 */
      const bannerHideTimers = {};

      function bannerStateKeys(containerId) {
        const base = String(containerId).replace(/StateBanner$/, '');
        return { status: base + 'Status', error: base + 'Error' };
      }

      /* 关掉横幅 = 连错误态一起清掉，否则下一次页面渲染它又会自己冒出来 */
      function hideStateBanner(containerId) {
        const el = document.getElementById(containerId);
        if (el) el.innerHTML = '';
        const keys = bannerStateKeys(containerId);
        /* 只把还是 error 的状态收掉：中途已经恢复成 ready 的不能被这条迟到的定时器改坏 */
        if (state[keys.status] === 'error') state[keys.status] = 'dismissed';
        if (state[keys.error]) state[keys.error] = null;
        if (bannerHideTimers[containerId]) {
          clearTimeout(bannerHideTimers[containerId]);
          delete bannerHideTimers[containerId];
        }
      }

      function renderStateBanner(containerId, status, errorObj, retryAction, emptyText, emptyBtnLabel, emptyBtnAction) {
        const el = document.getElementById(containerId);
        if (!el) return;
        if (bannerHideTimers[containerId]) {
          clearTimeout(bannerHideTimers[containerId]);
          delete bannerHideTimers[containerId];
        }
        if (status === 'loading') {
          el.innerHTML = '<div class="state-box"><div class="state-box-text"><span>正在等待宿主同步数据...</span><div class="skeleton-line" style="width:216px;margin-top:4px;"></div></div></div>';
        } else if (status === 'error' && errorObj) {
          const code = escapeHtml(errorObj.code || 'INTERNAL');
          const desc = escapeHtml(errorObj.message || ERROR_CODE_LABELS[errorObj.code] || '未知错误');
          el.innerHTML = '<div class="state-box error"><div class="state-box-text"><div><span class="error-code-pill">' + code + '</span><strong>' + desc + '</strong></div></div>' +
            '<div style="display:flex;align-items:center;gap:8px;flex:none;">' +
            (retryAction ? '<button class="btn btn-secondary" data-action="' + escapeHtml(retryAction) + '">重试</button>' : '') +
            '<button class="btn btn-secondary" data-action="banner.dismiss" data-banner="' + escapeHtml(containerId) + '" title="关闭提示" aria-label="关闭提示" style="padding:4px 9px;font-size:15px;line-height:1;">×</button>' +
            '</div>' +
            '</div>';
          /* 12 秒后自动收起：一直挂着的红条会让人以为故障还没过去 */
          bannerHideTimers[containerId] = setTimeout(function () { hideStateBanner(containerId); }, 12000);
        } else if (status === 'empty') {
          el.innerHTML = '<div class="state-box"><div class="state-box-text">' + escapeHtml(emptyText || '当前暂无数据') + '</div>' +
            (emptyBtnAction ? '<button class="btn btn-primary" data-action="' + escapeHtml(emptyBtnAction) + '">' + escapeHtml(emptyBtnLabel || '立即执行') + '</button>' : '') +
            '</div>';
        } else {
          el.innerHTML = '';
        }
      }

      /* =======================================================================
         SECTION 4: UNIFIED BRIDGE (cmd / res / evt / prg)
         ======================================================================= */
      function nextCmdId() {
        cmdSeq += 1;
        return 'c-' + String(cmdSeq).padStart(4, '0');
      }

      function sendCmd(action, payload, triggerBtn) {
        const id = nextCmdId();
        const envelope = {
          kind: 'cmd',
          id: id,
          action: action,
          payload: payload || {}
        };

        if (triggerBtn && triggerBtn.classList) {
          triggerBtn.classList.add('is-loading');
          triggerBtn.disabled = true;
        }

        return new Promise((resolve) => {
          pendingCmds.set(id, { action, triggerBtn, resolve });

          /* 超时策略：默认「只提醒、不判失败」。
             原因：前端无法知道宿主是否真的在执行。一旦判失败并放开按钮，
             用户重试就会产生第二次真实副作用（伪装写注册表、清日志、删快照、
             功耗墙下发），而第一次可能已经成功——重复执行比按钮卡住危险得多。
             只有明确只读、重试无副作用的命令才允许自动恢复按钮。 */
          const SAFE_TO_RETRY = [
            'device.refresh', 'app.init', 'app.diag', 'gpu.list',
            'logs.query', 'snapshots.query', 'unlock.query40',
            'update.check', 'about.load', 'device.select'
          ];
          /* 模态对话框整类豁免：dialog.browse 在宿主 UI 线程同步开原生窗口，
             用户翻目录久一点就超过 15 秒，超时后弹红字是纯误报。 */
          const NO_TIMEOUT = ['unlock.export40', 'dialog.browse', 'dialog.save', 'dialog.confirm', 'dialog.pick'];
          const retrySafe = SAFE_TO_RETRY.includes(action);
          // 只跳过计时器。浏览目录与下载操作仍需投递到宿主。
          if (!NO_TIMEOUT.includes(action) && action !== 'update.download') setTimeout(function () {
            if (!pendingCmds.has(id)) return;   // 已正常回执
            if (!retrySafe) {
              // 有副作用的命令：先提醒（保留 pending 与按钮，避免用户重试造成并发）；
              // 但再等 60 秒仍无回执就必须进终态，否则宿主真挂死时按钮会永久转圈。
              try {
                showToast('任务仍在执行，请勿重复点击：' + action, 'warn');
              } catch (e) { }
              setTimeout(function () {
                if (!pendingCmds.has(id)) return;
                pendingCmds.delete(id);
                try {
                  if (triggerBtn && triggerBtn.classList) {
                    triggerBtn.classList.remove('is-loading');
                    triggerBtn.disabled = false;
                  }
                } catch (e) { }
                try {
                  if(action==='unlock.gen3'||action==='unlock.bench40'||action==='unlock.install40'||action==='unlock.remove40'||action==='update.apply'||action==='settings.save')
                    resolve({ok:false,error:{code:'TIMEOUT',message:'操作结果未知，请核对状态。'}});
                  showToast('结果未知：' + action + ' 长时间无响应，请关闭软件后重新打开确认实际状态', 'error');
                } catch (e) { }
              }, 60000);
              return;
            }
            pendingCmds.delete(id);
            try {
              if (triggerBtn && triggerBtn.classList) {
                triggerBtn.classList.remove('is-loading');
                triggerBtn.disabled = false;
              }
            } catch (e) { }
            if (action !== 'update.check') try { showToast('命令超时未响应：' + action + '，请重试', 'error'); } catch (e) { }
            try { resolve({ ok: false, data: null, error: { code: 'TIMEOUT', message: '命令超时' } }); } catch (e) { }
          }, action === 'update.check' ? 65000 : action === 'unlock.query40' ? 35000 : retrySafe ? 15000 : 600000);
          if (hasHost) {
            try {
              window.chrome.webview.postMessage(envelope);
            } catch (err) {
              handleIncomingEnvelope({
                kind: 'res',
                id: id,
                action: action,
                payload: { ok: false, data: null, error: { code: 'INTERNAL', message: String(err) } }
              });
            }
          } else {
            handleIncomingEnvelope({ kind:'res', id, action, payload:{ok:false,error:{code:'INTERNAL', message:'请在桌面程序内操作'}} });
          }
        });
      }

      function handleIncomingEnvelope(raw) {
        if (!raw) return;
        let msg = raw;
        if (typeof raw === 'string') {
          try {
            msg = JSON.parse(raw);
          } catch (err) {
            // 单条消息格式错误不能把整条通道弄断
            console.error('[HX] 无法解析宿主消息:', err, String(raw).slice(0, 200));
            return;
          }
        }
        if (!msg || !msg.kind) return;

        if (msg.kind === 'evt') {
          receivedAnyEvt = true;
          document.getElementById('hostNotice').hidden = true;
          handleEvent(msg.action, msg.payload || {});
        } else if (msg.kind === 'prg') {
          handleProgress(msg.id, msg.action, msg.payload || {});
        } else if (msg.kind === 'res') {
          const pending = pendingCmds.get(msg.id);
          if (pending) {
            pendingCmds.delete(msg.id);
            if (pending.triggerBtn && pending.triggerBtn.classList) {
              pending.triggerBtn.classList.remove('is-loading');
              pending.triggerBtn.disabled = false;
            }
            handleCommandResponse(pending.action, msg.payload || {}, pending.resolve);
            if (pending.action.startsWith('unlock.') && pending.action !== 'unlock.query40') { resetLatch(); renderUnlockPage(); }
          } else {
            handleCommandResponse(msg.action, msg.payload || {}, null);
          }
        }
      }

      function handleCommandResponse(action, resPayload, resolve) {
        // 后台检查的回执不应清掉前台任务的进度。
        if (action?.startsWith('update.')) {
          if (resolve) resolve(resPayload);
          return;
        }
        try {
          const bar0 = document.getElementById('globalBusyBar');
          if (bar0) bar0.classList.remove('active');
        } catch (e) { }
        const ok = !!resPayload.ok;
        const err = resPayload.error;
        // 追加型动作不能在无主回执里执行：logs.query 会改列表长度，
        // 迟到执行等于把同一批日志重复插一次。
        if (resolve === null && (action === 'logs.query' || action === 'logs.loadMore')) {
          try { console.warn('[HX] 迟到的日志回执已忽略:', action); } catch (e) { }
          return;
        }
        // resolve === null 表示迟到的回执（pendingCmds 里已没有这条命令）。
        // 此时不能弹错误、不能把页面画成错误态——操作可能早就成功了，
        // 弹一条红字只会让用户以为刚失败，进而重复操作。
        if (!ok && err && resolve === null) {
          try { console.warn('[HX] 迟到的失败回执已忽略:', action, err); } catch (e) { }
          return;
        }
        // 用户主动取消不是错误：红字会让人以为出问题了
        if (action === 'unlock.export40' && !ok) {
          showToast(err?.message || '导出失败', err?.code === 'CANCELLED' ? 'info' : 'error');
          if (resolve) resolve(resPayload);
          return;
        }
        if (action === 'unlock.query40' || action === 'unlock.gen3' || action === 'unlock.bench40') {
          if (resolve) resolve(resPayload);
          return;
        }
        if (!ok && err && (err.code === 'CANCELLED' || err.code === 'BUSY')) {
          const softMsg = err.code === 'CANCELLED'
            ? (err.message || '已取消')
            : (err.message || '操作正在进行中');
          try { showToast(softMsg, err.code === 'CANCELLED' ? 'info' : 'warn'); } catch (e) { }
          if (resolve) { try { resolve({ ok: false, error: err }); } catch (e) { } }
          return;
        }
        if (!ok && err) {
          const code = err.code || 'INTERNAL';
          const cn = ERROR_CODE_LABELS[code] || '';
          const fullMsg = '[' + code + '] ' + (err.message || cn || '操作失败');
          showToast(fullMsg, 'error');

          if (action.startsWith('device.')) { state.deviceStatus = 'error'; state.deviceError = err; renderDevicePage(); }
          else if (action.startsWith('unlock.')) { state.unlockStatus = 'error'; state.unlockError = err; renderUnlockPage(); }
          else if (action.startsWith('spoof.')) { state.spoofStatus = 'error'; state.spoofError = err; renderSpoofPage(); }
          else if (action.startsWith('power.')) { state.powerStatus = 'error'; state.powerError = err; renderPowerPage(); }
          else if (action.startsWith('dlss.')) { state.dlssStatus = 'error'; state.dlssError = err; renderDlssPage(); }
          else if (action.startsWith('overlay.')) { state.overlayStatus = 'error'; state.overlayError = err; renderOverlayPage(); }
          else if (action.startsWith('dual.')) { state.dualStatus = 'error'; state.dualError = err; renderDualPage(); }
          else if (action.startsWith('snapshot.') || action.startsWith('factory.')) { state.maintenanceStatus = 'error'; state.maintenanceError = err; renderMaintenancePage(); }
          else if (action.startsWith('logs.')) { state.logsStatus = 'error'; state.logsError = err; renderLogsPage(); }
        } else if (ok) {
          const data = resPayload.data || {};
          if (action === 'dialog.browse' && data.path && state.lastBrowseTargetId) {
            const inputEl = document.getElementById(state.lastBrowseTargetId);
            if (inputEl) inputEl.value = data.path;
          } else if (action === 'logs.query' && Array.isArray(data.items)) {
            /* offset=0 是「进页面/刷新」→ 必须替换；
               offset>0 是「加载更多」→ 才追加，并按 时间+内容 去重兜底。
               原来无条件 concat，进一次页面就把同样的最后 200 条再插一遍。 */
            const off = typeof data.offset === 'number' ? data.offset : 0;
            if (off === 0) {
              state.logsList = data.items.slice();
            } else {
              const seen = {};
              state.logsList.forEach(function (it) {
                seen[(it.at || '') + '|' + (it.text || '')] = 1;
              });
              const added = data.items.filter(function (it) {
                return !seen[(it.at || '') + '|' + (it.text || '')];
              });
              state.logsList = state.logsList.concat(added);
            }
            state.logsStatus = 'ready';
            renderLogsPage();
          } else if (action === 'logs.clear') {
            state.logsList = [];
            renderLogsPage();
            showToast('日志已清空', 'success');
          } else if (action !== 'app.init' && action !== 'app.ready' && !action.startsWith('window.') && !action.startsWith('theme.')) {
            if (data.message) {
              showToast(data.message, 'success');
            }
          }
        }
        if (resolve) resolve(resPayload);
      }

      function handleProgress(id, action, prg) {
        const percent = typeof prg.percent === 'number' ? prg.percent : 0;
        const stage = prg.stage || '执行中';
        const detail = prg.detail ? ' (' + prg.detail + ')' : '';

        if (action && action.startsWith('update.')) {
          if (flow.phase === 'downloading' && pendingCmds.get(id)?.action === 'update.download') renderDownload(prg);
        } else {
          /* 页面里并不存在 #dlssProgressWrap（10 个页面都没有这个 id），
             原来的写法把所有非 update 的进度都写进了 null——
             解锁 / 回滚 / 部署期间唯一反馈就是按钮变暗，看起来像卡死。
             这里回落到顶部全局忙碌条：#globalBusyBar 一直没人点亮，正好用它。 */
          const bar = document.getElementById('globalBusyBar');
          if (bar) {
            bar.classList.add('active');
            const txt = document.getElementById('globalBusyText');
            if (txt) {
              txt.textContent = stage + detail +
                (percent > 0 ? ' ' + Math.round(percent) + '%' : '');
            }
          }
        }
      }

      function applySettingsState() {
        const sel = document.getElementById('cfgUpdateSource');
        if (sel && state.settingsState) {
          sel.value = state.settingsState.updateSource || 'auto';
          if (sel.parentElement.__hxMenu) buildHxSelectMenu(sel.parentElement);
        }
      }

      function handleEvent(action, payload) {
        switch (action) {
          case 'device.snapshot':
            if (payload.generation < (state.deviceSnapshot?.generation || 0)) break;
            state.deviceSnapshot = payload;
            state.deviceStatus = (payload && payload.gpu && payload.gpu.name) ? 'ready' : 'empty';
            state.deviceError = null;
            renderDevicePage();
            break;
          case 'sensors.tick': {
            const snap = state.deviceSnapshot;
            if (!snap || snap.gpu.key !== payload.key || snap.generation !== payload.generation ||
                payload.sequence <= (snap.sensors?.sequence || 0)) break;
            snap.sensors = payload;
            if (state.currentPage === 'device' && !motionPaused && !isWindowMinimized && !isPageHidden) renderSensorsSection();
            break;
          }
          case 'thermal.state':
            state.thermal = payload;
            if (!motionPaused && state.currentPage === 'device') renderTemperatures();
            break;
          case 'window.activity':
            motionPaused = payload.moving;
            isWindowMinimized = payload.minimized;
            document.body.classList.toggle('window-moving', motionPaused || isWindowMinimized);
            resumeAnimations();
            break;
          case 'about.state':
            renderAbout(payload);
            break;
          case 'gpu.list':
            state.gpuList = Array.isArray(payload.gpus) ? payload.gpus : [];
            document.getElementById('deviceSelector').innerHTML = state.gpuList.map(g =>
              '<option value="' + escapeHtml(g.key) + '"' + (g.key === payload.selected ? ' selected' : '') + '>' +
              escapeHtml(g.currentDesc + (g.bus ? ' · ' + g.bus : '')) + '</option>').join('') || '<option value="">未发现设备</option>';
            renderGpuListSection();
            break;
          case 'unlock.state':
            state.unlockState = payload;
            state.unlockStatus = 'ready';
            state.unlockError = null;
            renderUnlockPage();
            break;
          case 'spoof.models':
            state.spoofModels = payload;
            if (payload && payload.recommended && !state.selectedSpoofTarget) {
              state.selectedSpoofTarget = payload.recommended;
            }
            renderSpoofModelsDropdown();
            renderSpoofPage();
            break;
          case 'spoof.state':
            const previous = selectedSpoofGpu()?.key;
            state.spoofState = payload;
            state.selectedSpoofSlot = payload.gpus.find(g => g.key === previous)?.slot ?? (payload.gpus.length === 1 ? payload.gpus[0].slot : -1);
            state.selectedSpoofTarget = selectedSpoofGpu()?.targetName || '';
            renderSpoofModelsDropdown();
            state.spoofStatus = (payload && Array.isArray(payload.gpus) && payload.gpus.length > 0) ? 'ready' : 'empty';
            state.spoofError = null;
            renderSpoofPage();
            break;
          case 'power.state':
            state.powerState = payload;
            state.powerStatus = 'ready';
            state.powerError = null;
            renderPowerPage();
            break;
          case 'dlss.state':
            state.dlssState = payload;
            state.dlssStatus = 'ready';
            state.dlssError = null;
            renderDlssPage();
            break;
          case 'overlay.state':
            state.overlayState = payload;
            state.overlayStatus = 'ready';
            state.overlayError = null;
            renderOverlayPage();
            break;
          case 'dual.state': {
            /* 后端发的是嵌套结构 render/display/virtual + boundGames 计数，
               前端历史代码读的是扁平的 hasRenderGpu/renderGpuName…
               这里做一次归一化，避免「显示卡/渲染卡永远未检测到」。
               注意：字段以宿主为准，前端只做映射，不再另存一份数据。 */
            const d0 = payload || {};
            const r0 = d0.render || {};
            const g0 = d0.display || {};
            const v0 = d0.virtual || {};
            d0.hasRenderGpu = !!r0.present;
            d0.renderGpuName = r0.name || '';
            d0.renderGpuPciId = r0.pciId || '';
            d0.hasDisplayGpu = !!g0.present;
            d0.displayGpuName = g0.name || '';
            d0.displayGpuPciId = g0.pciId || '';
            d0.hasVirtualGpu = !!v0.present;
            d0.virtualGpuName = v0.name || '';
            /* 计数必须与列表同源。
               后端绑定的 boundGames 是注册表里「图形首选项」的条目数，
               而列表用的是 bindings（当前恒为空）——
               结果就是同一屏出现「共 2 款」+「暂无绑定游戏」，自相矛盾。
               在列表真正接上之前，一律以列表长度为准，宁可是 0。 */
            d0.boundGamesCount = Array.isArray(d0.boundApps) ? d0.boundApps.length : 0;
            if (!Array.isArray(d0.boundApps)) {
              d0.boundApps = Array.isArray(d0.bindings) ? d0.bindings : [];
            }
            state.dualState = d0;
            state.dualStatus = 'ready';
            state.dualError = null;
            renderDualPage();
            break;
          }
          case 'maintenance.snapshots':
            state.snapshots = Array.isArray(payload.items) ? payload.items : [];
            state.maintenanceStatus = state.snapshots.length > 0 ? 'ready' : 'empty';
            state.maintenanceError = null;
            renderMaintenancePage();
            break;
          case 'app.version': {
            document.getElementById('aboutVersion').textContent = 'v' + payload.version;
            // 版本号由宿主推送，不在页面里写死
            const verEl0 = document.getElementById('titlebarVersionBadge');
            state.preview = payload.preview === true;
            state.appVersion = payload.version;
            scheduleUpdate();
            if (payload.pcs2) renderPcs2(payload.pcs2);
            if (verEl0 && payload.version) verEl0.textContent = 'v' + payload.version + (state.preview ? ' · 只读预览' : '');
            renderUnlockPage();
            renderUpdatePage();
            break;
          }
          case 'settings.state':
            /* 只缓存 + 交给唯一写入点 applySettingsState()。
               事件可能早于用户打开更新页，切页时还会再用缓存填一次。 */
            state.settingsState = payload || {};
            applySettingsState();
            break;
          case 'update.state':
            state.updateState = payload;
            if (payload && payload.currentVersion) {
              const verEl = document.getElementById('titlebarVersionBadge');
              if (verEl) verEl.textContent = 'v' + payload.currentVersion + (state.preview ? ' · 只读预览' : '');
            }
            renderUpdatePage();
            break;
          case 'theme.apply':
            applyThemeVisual(payload.theme === 'light' ? 'light' : 'dark');
            break;
        }
      }

      /* =======================================================================
         PAGE RENDERERS (10 PAGES, 3-STATE COMPLIANT, HIGH VISUAL DENSITY)
         ======================================================================= */

      // 1. DEVICE PAGE RENDERER
      function renderDevicePage() {
        renderStateBanner(
          'deviceStateBanner',
          state.deviceStatus,
          state.deviceError,
          'device.refresh',
          '未检测到受支持的显卡设备，请检查物理插槽或重新扫描。',
          '重新扫描硬件',
          'device.refresh'
        );

        const snap = state.deviceSnapshot;
        const gpu = snap && snap.gpu ? snap.gpu : null;

        // Sidebar footer update
        const sideModel = document.getElementById('sidebarGpuModel');
        const sideBus = document.getElementById('sidebarBusText');
        const sideDot = document.getElementById('sidebarBusDot');
        if (sideModel) sideModel.textContent = gpu && gpu.model ? gpu.model : '未知';
        if (sideBus) sideBus.textContent = gpu && gpu.bus ? gpu.bus : '未知';
        if (sideDot) sideDot.style.background = (gpu && gpu.name) ? 'var(--success)' : 'var(--text-muted)';

        // Hero Banner
        const nameEl = document.getElementById('heroGpuDisplayName');
        const badgeEl = document.getElementById('heroSpoofBadge');
        const tagsEl = document.getElementById('heroGpuTags');
        if (nameEl) nameEl.textContent = gpu && (gpu.displayName || gpu.name) ? (gpu.displayName || gpu.name) : '未知显卡设备';
        if (badgeEl) {
          if (!gpu || !gpu.name) {
            badgeEl.className = 'tag';
            badgeEl.textContent = '未知状态';
          } else if (gpu.isSpoofed) {
            badgeEl.className = 'tag success';
            badgeEl.textContent = '伪装生效 (' + valOrUnknown(gpu.model) + ')';
          } else {
            badgeEl.className = 'tag accent';
            badgeEl.textContent = gpu.supported ? 'CMP 已识别' : '仅监控';
          }
        }
        if (tagsEl) {
          tagsEl.innerHTML =
            '<span class="tag" title="显存容量与位宽类型">' + escapeHtml(valOrUnknown(gpu && gpu.vram)) + '</span>' +
            '<span class="tag accent" title="当前显卡驱动版本">驱动 ' + escapeHtml(valOrUnknown(gpu && gpu.driverVersion)) + '</span>';
        }

        // 3D Card Labels
        // 三个风扇分工：左=品牌标记(RX/HX)，中=纯数字型号，右=芯片代号
        const bBrand = document.getElementById('gpu3dBadgeBrand');
        const bModel = document.getElementById('gpu3dBadgeModel');
        const bChip = document.getElementById('gpu3dBadgeChip');
        const bBack = document.getElementById('gpu3dBackText');
        const bLight = document.getElementById('gpu3dLightbarText');
        if (bBrand) bBrand.textContent = gpu?.supported ? 'HX' : 'GPU';
        if (bModel) bModel.textContent = digitsOnly(gpu && gpu.model);
        if (bChip) bChip.textContent = gpu && gpu.chip ? gpu.chip : '--';
        if (bBack) bBack.textContent = gpu?.chip || 'GPU';
        const shortcut = document.querySelector('#view-device .hero-actions-right');
        if (shortcut) shortcut.hidden = !gpu?.supported;
        if (bLight) bLight.textContent = shortModelName(gpu && gpu.model);

        // PCIe Lanes
        const pcieTxt = document.getElementById('pcieFormattedText');
        const lanesGrid = document.getElementById('pcieLanesGrid');
        if (pcieTxt) {
          pcieTxt.textContent = gpu && gpu.pcieFormatted
            ? ('PCIe 链路: ' + gpu.pcieFormatted)
            : 'PCIe 链路状态: 未知';
        }
        if (lanesGrid) {
          const activeWidth = gpu && gpu.pcieWidth ? parseInt(gpu.pcieWidth, 10) || 0 : 0;
          const pins = lanesGrid.querySelectorAll('.lane-pin');
          pins.forEach((pin, idx) => {
            pin.classList.toggle('inactive', idx >= activeWidth);
          });
        }

        renderSensorsSection();
        renderSystemMatrixSection();
        renderGpuListSection();
      }

      function renderTemperatures() {
        const s = state.deviceSnapshot?.sensors;
        const t = state.thermal;
        for (const id of ['cpu','board','disk','memory']) {
          const gpu = id === 'memory';
          const entry = gpu ? {value:s?.valid ? s.memoryTemp : null, source:'NVML'} : t?.[id];
          const time = Date.parse((gpu ? s : t)?.capturedAt);
          const el = document.getElementById(id+'Temp');
          const expired = Date.now()-time > (gpu ? 9000 : 35000);
          const value = !Number.isFinite(entry?.value) ? '未提供' : expired ? '已过期' : entry.value.toFixed(1)+' °C';
          if (el.textContent !== value) el.textContent = value;
          el.title = entry?.source ? entry.source + ' · ' + new Date(time).toLocaleTimeString() : '设备未提供可核实的读数';
        }
      }
      function renderSensorsSection() {
        renderTemperatures();
        const snap = state.deviceSnapshot;
        const s = snap && snap.sensors ? snap.sensors : null;
        const valid = !!s?.valid && !(Date.now()-Date.parse(s.capturedAt)>9000);

        const cards = ['gaugeCardTemp', 'gaugeCardFan', 'gaugeCardPower', 'gaugeCardMem'];
        cards.forEach(id => {
          const el = document.getElementById(id);
          if (el) el.classList.toggle('sensor-invalid', !valid);
        });

        const ringTemp = document.getElementById('ringGpuTemp');
        const txtTemp = document.getElementById('textGpuTemp');
        const subTemp = document.getElementById('subGpuTemp');

        const ringFan = document.getElementById('ringFanPercent');
        const txtFan = document.getElementById('textFanPercent');
        const subFan = document.getElementById('subFanUtil');

        const ringPwr = document.getElementById('ringBoardPower');
        const txtPwr = document.getElementById('textBoardPower');
        const subPwr = document.getElementById('subBoardPower');

        const ringMem = document.getElementById('ringMemUsed');
        const txtMem = document.getElementById('textMemUsed');
        const subMem = document.getElementById('subMemClock');

        if (!valid) {
          document.querySelectorAll('#barGpuTemp,#barFanPercent,#barBoardPower,#barMemUsed').forEach(el => el.style.width = '0%');
          if (ringTemp) ringTemp.style.strokeDashoffset = '60';
          const unavailable = s?.valid ? '已过期' : '不可用';
          if (txtTemp) { txtTemp.textContent = unavailable; txtTemp.title=''; }
          if (txtFan) txtFan.title='';
          const reactor=document.getElementById("powerReactorValText");
          if(reactor) reactor.textContent=unavailable;
          if (subTemp) subTemp.innerHTML = '<span class="gs-k">降频阈值</span><span class="gs-v">--</span><span class="gs-k">关断阈值</span><span class="gs-v">--</span>';

          if (ringFan) ringFan.style.strokeDashoffset = '60';
          if (txtFan) txtFan.textContent = unavailable;
          if (subFan) subFan.innerHTML = '<span class="gs-k">核心负载</span><span class="gs-v">--</span><span class="gs-k">性能状态</span><span class="gs-v">--</span>';

          if (ringPwr) ringPwr.style.strokeDashoffset = '60';
          if (txtPwr) txtPwr.textContent = unavailable;
          if (subPwr) subPwr.innerHTML = '<span class="gs-k">功耗上限</span><span class="gs-v">--</span><span class="gs-k">默认上限</span><span class="gs-v">--</span>';

          if (ringMem) ringMem.style.strokeDashoffset = '60';
          if (txtMem) txtMem.textContent = unavailable;
          if (subMem) subMem.innerHTML = '<span class="gs-k">核心频率</span><span class="gs-v">--</span><span class="gs-k">显存频率</span><span class="gs-v">--</span>';
          return;
        }

        const flashVal = el => {
          if (motionPaused || isPerfLow || el.dataset.last === el.textContent) return;
          el.dataset.last = el.textContent;
          el.animate([{opacity:.68},{opacity:1}], {duration:220});
        };

        const tempRatio = Math.max(0, Math.min(1, (s.temp || 0) / (s.tempShutdownC || Infinity)));
        if (ringTemp) ringTemp.style.strokeDashoffset = String(60 * (1 - tempRatio));
        const barTemp = document.getElementById('barGpuTemp'); if (barTemp) barTemp.parentElement.hidden = !s.tempShutdownC;
        if (barTemp) barTemp.style.width = (tempRatio * 100).toFixed(1) + '%';
        if (txtTemp) { txtTemp.title = '数据源 ' + (s.source || '未知'); txtTemp.innerHTML = escapeHtml(s.temp == null ? '—' : s.temp.toFixed(1)) + '<span class="gauge-unit">°C</span>'; flashVal(txtTemp); }
        const tempSubStr = '降频 ' + valOrUnknown(s.tempSlowdownC, '°C') + ' / 关断 ' + valOrUnknown(s.tempShutdownC, '°C');
        if (subTemp) {
          subTemp.innerHTML =
            '<span class="gs-pair">高温阈值 <strong>' + escapeHtml(valOrUnknown(s.tempSlowdownC, '°C')) + '</strong></span>' +
            '<span class="gs-pair">保护 <strong>' + escapeHtml(valOrUnknown(s.tempShutdownC, '°C')) + '</strong></span>';
        }
        // 明细已由卡片下方的 .gauge-sub 展示，这里不再给整卡挂 title：
        // 原生 title 悬停时会弹出系统样式的小方框，和界面风格不符

        const fanRatio = Math.max(0, Math.min(1, (s.fanPercent || 0) / 100));
        if (ringFan) ringFan.style.strokeDashoffset = String(60 * (1 - fanRatio));
        const barFan = document.getElementById('barFanPercent'); if (barFan) barFan.style.width = (fanRatio * 100).toFixed(1) + '%';
        if (txtFan) { txtFan.innerHTML = escapeHtml(valOrUnknown(s.fanPercent)) + '<span class="gauge-unit">%</span>'; flashVal(txtFan); }
        if (txtFan) txtFan.title = (s.fans || []).map((v,i) => '风扇 ' + (i+1) + ' · ' + valOrUnknown(v,'%')).join('  ');
        const fanSubStr = '负载 ' + valOrUnknown(s.utilPercent, '%') + ' · ' + valOrUnknown(s.pstate);
        if (subFan) {
          subFan.innerHTML = s.fans?.length > 1 ? escapeHtml(s.fans.map((v,i) => '风扇' + (i+1) + ' ' + valOrUnknown(v,'%')).join(' · ')) :
            '<span class="gs-pair">核心负载 <strong>' + escapeHtml(valOrUnknown(s.utilPercent, '%')) + '</strong></span>' +
            '<span class="gs-pair">状态 <strong>' + escapeHtml(valOrUnknown(s.pstate)) + '</strong></span>';
        }
        // 同上：风扇卡不挂 title，避免系统小方框

        const pwrLimit = s.powerLimit || s.powerDefaultLimit || Infinity;
        const pwrRatio = Math.max(0, Math.min(1, (s.powerDraw || 0) / pwrLimit));
        if (ringPwr) ringPwr.style.strokeDashoffset = String(60 * (1 - pwrRatio));
        const barPwr = document.getElementById('barBoardPower'); if (barPwr) barPwr.style.width = (pwrRatio * 100).toFixed(1) + '%';
        if (txtPwr) { txtPwr.innerHTML = escapeHtml(s.powerDraw == null ? '—' : s.powerDraw.toFixed(1)) + '<span class="gauge-unit">W</span>'; flashVal(txtPwr); }
        const pwrSubStr = '上限 ' + valOrUnknown(s.powerLimit, 'W') + ' / 默认 ' + valOrUnknown(s.powerDefaultLimit, 'W');
        if (subPwr) {
          subPwr.innerHTML =
            '<span class="gs-pair">功耗上限 <strong>' + escapeHtml(valOrUnknown(s.powerLimit, 'W')) + '</strong></span>' +
            '<span class="gs-pair">默认 <strong>' + escapeHtml(valOrUnknown(s.powerDefaultLimit, 'W')) + '</strong></span>';
        }
        // 同上：功耗卡不挂 title

        const memTotal = s.memTotalMB || Infinity;
        const memRatio = Math.max(0, Math.min(1, (s.memUsedMB || 0) / memTotal));
        if (ringMem) ringMem.style.strokeDashoffset = String(60 * (1 - memRatio));
        const barMem = document.getElementById('barMemUsed'); if (barMem) barMem.style.width = (memRatio * 100).toFixed(1) + '%';
        if (txtMem) { txtMem.innerHTML = escapeHtml(valOrUnknown(s.memUsedMB)) + '<span class="gauge-unit">MB</span>'; flashVal(txtMem); }
        const memSubStr = '核心 ' + valOrUnknown(s.coreClock, 'MHz') + ' · 显存 ' + valOrUnknown(s.memClock, 'MHz');
        if (subMem) {
          subMem.innerHTML =
            '<span class="gs-pair">核心 <strong>' + escapeHtml(valOrUnknown(s.coreClock, 'MHz')) + '</strong></span>' +
            '<span class="gs-pair">显存 <strong>' + escapeHtml(valOrUnknown(s.memClock, 'MHz')) + '</strong></span>';
        }
        // 同上：显存卡不挂 title

        const pVal = document.getElementById('powerReactorValText');
        const pSub = document.getElementById('powerReactorSubText');
        if (pVal) pVal.textContent = s.powerDraw == null ? '—' : s.powerDraw.toFixed(1) + ' W';
        if (pSub) pSub.textContent = valOrUnknown(s.coreClock,' MHz');
      }

      setInterval(() => {
        if (state.currentPage !== 'device' || isPageHidden || motionPaused || isWindowMinimized) return;
        const time = Date.parse(state.deviceSnapshot?.sensors?.capturedAt);
        if (Date.now()-time > 9000) renderSensorsSection();
      }, 3000);

      function renderSystemMatrixSection() {
        const snap = state.deviceSnapshot;
        const sys = snap && snap.system ? snap.system : null;
        const flags = snap && snap.flags ? snap.flags : null;
        const matrixEl = document.getElementById('deviceSystemMatrix');
        const flagBadge = document.getElementById('deviceFlagsSummary');

        if (flagBadge) {
          if (!flags) {
            flagBadge.className = 'tag';
            flagBadge.textContent = '权限未知';
          } else {
            flagBadge.className = flags.isAdmin ? 'tag success' : 'tag danger';
            flagBadge.textContent = (flags.isAdmin ? '管理员权限' : '无管理员权限') +
              ' · 省电守护' + (flags.isPowerSaverRunning ? '运行中' : '已关闭');
          }
        }

        if (!matrixEl) return;
        if (!sys) {
          matrixEl.innerHTML = '<div class="state-box" style="grid-column:1/-1;"><div class="state-box-text">系统信息未知</div></div>';
          return;
        }
        const gpu = snap && snap.gpu ? snap.gpu : {};

        const cells = [
          { title: '核心与设备标识', sub: valOrUnknown(gpu.chip) + ' · ' + valOrUnknown(gpu.deviceId) + ' · 总线 ' + valOrUnknown(gpu.bus), tone: 'pass' },
          { title: '处理器', sub: valOrUnknown(sys.cpuName) + ' · ' + valOrUnknown(sys.cpuCores), tone: 'pass' },
          { title: '主板与内存', sub: valOrUnknown(sys.motherboard) + ' · ' + valOrUnknown(sys.memory), tone: 'pass' },
          { title: '操作系统', sub: valOrUnknown(sys.os) + ' · 运行 ' + valOrUnknown(sys.uptime), tone: 'pass' },
          { title: '系统引导', sub: (sys.uefi == null ? '引导未知' : sys.uefi ? 'UEFI' : '传统引导') + ' · 安全启动' + (sys.secureBoot == null ? '未知' : sys.secureBoot ? '开启' : '关闭'), tone: sys.uefi == null || sys.secureBoot == null ? '' : sys.secureBoot ? 'warn' : 'pass' },
          { title: 'HAGS 硬件调度', sub: sys.hags ? '已开启' : '未开启', tone: sys.hags ? 'pass' : 'warn' }
        ];

        matrixEl.innerHTML = cells.map(c =>
          '<div class="matrix-item">' +
            '<div class="matrix-icon-box ' + c.tone + '">' +
              '<svg class="svg-icon" viewBox="0 0 24 24"><circle class="svg-tone" cx="12" cy="12" r="8.5"/><path d="M5.5 12.5l4.5 4.5L19 7.5"/></svg>' +
            '</div>' +
            '<div>' +
              '<div class="matrix-title">' + escapeHtml(c.title) + '</div>' +
              '<div class="matrix-sub">' + escapeHtml(c.sub) + '</div>' +
            '</div>' +
          '</div>'
        ).join('');
      }

      function renderGpuListSection() {
        const container = document.getElementById('gpuListContainer');
        const badge = document.getElementById('gpuListCountBadge');
        const list = state.gpuList || [];
        if (badge) badge.textContent = list.length + ' 张卡';
        if (!container) return;

        if (list.length === 0) {
          container.innerHTML = '<div class="state-box"><div class="state-box-text">未检测到显卡槽位数据</div><button class="btn btn-secondary" data-action="device.refresh">重新读取</button></div>';
          return;
        }

        container.innerHTML = '<table class="data-table"><thead><tr>' +
          '<th title="slot">槽位</th><th title="detectedModel">物理型号</th><th>核心 / 显存</th><th title="currentDesc">当前型号</th><th title="targetName">目标伪装</th><th>状态</th>' +
          '</tr></thead><tbody>' +
          list.map(g =>
            '<tr>' +
              '<td>#' + escapeHtml(g.slot) + '</td>' +
              '<td>' + escapeHtml(valOrUnknown(g.detectedModel)) + '</td>' +
              '<td>' + escapeHtml(valOrUnknown(g.chip)) + ' / ' + escapeHtml(valOrUnknown(g.vram)) + '</td>' +
              '<td>' + escapeHtml(valOrUnknown(g.currentDesc)) + '</td>' +
              '<td>' + escapeHtml(valOrUnknown(g.targetName)) + '</td>' +
              '<td>' +
                (g.supported ? '<span class="tag accent">' + (g.isSpoofed ? '已改名' : '可管理') +
                  '</span>' : '<span class="tag">' + (g.healthy === false ? '设备异常' : '仅查看') + '</span>') +
              '</td>' +
            '</tr>'
          ).join('') +
          '</tbody></table>';
      }

      function selectedSpoofGpu() {
        return (state.spoofState?.gpus || []).find(g => g.slot === state.selectedSpoofSlot);
      }
      // 40HX 的独立预检已核对内嵌固件，不等待 90HX 的引导扫描。
      function firmware40Version() {
        return state.forty && 'version' in state.forty ? state.forty.version : state.unlockState?.export40Version;
      }
      let query40Task, intent40 = 0, query40Error = '';
      function unavailableReason() {
        const u = state.unlockState;
        if (state.preview) return '只读预览版不执行写入。';
        if (state.selectedUnlockCard === '40HX') {
          if (state.writing40) return '40HX 操作进行中，请勿关闭软件。';
          if (state.querying40) return '正在核对显卡和系统启动环境…';
          if (!state.forty) return query40Error || '请先查询设备状态。';
          if (!firmware40Version()) return '40HX 固件未通过完整性检查，请重新下载完整的正式版。';
          if (state.forty.pending || !state.forty.canInstall || !state.forty.deviceKey || !state.forty.bootKey)
            return state.forty.reason || '设备或引导环境未通过核对。';
          return '';
        }
        if (!u) return '正在读取设备与引导状态…';
        if (u.firmware90 !== true) return '90HX 文件未通过完整性检查，安装已暂停。';
        if (!u.has90) return '需要唯一在场且驱动正常的 CMP 90HX。';
        if (u.mode === 'Unknown') return '请先点击「检测状态」核对引导。';
        if (!u.channels?.some(c=>c.id===state.selectedUnlockChannel && c.available)) return '当前引导环境不支持所选通道。';
        return '';
      }
      function setLatch(open) {
        const cover = document.getElementById('safetyCover');
        const button = document.getElementById('btnUnlockInstall');
        if (!open) intent40++;
        state.safetyCoverOpen = open;
        cover.classList.toggle('open', open);
        cover.parentElement.classList.toggle('armed', open);
        cover.setAttribute('aria-expanded', String(open));
        cover.querySelector('.safety-cover-label span').textContent = open ? '合上保护盖' : '掀开保护盖';
        const blocked=unavailableReason();
        const checkOnly = open && state.selectedUnlockCard === '40HX' && !!blocked && !state.preview && !state.writing40;
        button.classList.toggle('check-only', checkOnly);
        if (state.selectedUnlockCard === '40HX')
          document.getElementById('unlockTriggerText').textContent = checkOnly ?
            (state.querying40 ? '查看检测结果' : '检查解锁条件') : '40HX 一键解锁';
        button.disabled = !open || (!!blocked && !checkOnly) || button.classList.contains('is-loading');
        button.title = checkOnly ? '通过检测后仍需确认，检测不会写入引导' : blocked || '掀盖并确认后执行';
        if (blocked) document.getElementById('unlockActionSummaryText').textContent = blocked;
      }
      function resetLatch() { setLatch(false); }

      function allowed40Tool(train) {
        return state.selectedUnlockCard==='40HX' && !state.preview && !state.querying40 && !state.writing40 &&
          !!firmware40Version() && !!state.forty?.deviceKey &&
          (!train || (state.forty.canTrain && !state.forty.pending));
      }
      function renderMetrics40(report) {
        const text = (id,value) => document.getElementById(id).textContent=value;
        const test = report?.diagnostic;
        const link = report?.link || {};
        const gen = test?.gen ?? link.gen;
        const width = test?.width ?? link.width;
        const max = test?.maxGen ?? link.maxGen;
        const bar = test?.barMiB ?? link.barMiB;
        const speed = (g,w) => (g ? 'Gen' + g : '—') + (w ? ' ×' + w : '');
        text('link40',speed(gen,width));
        text('capacity40',max ? '报告上限 ' + speed(max,link.maxWidth) : '设备上限未知');
        document.getElementById('link40').classList.toggle('passed',gen>=3);
        const lanes=document.getElementById('lanes40');
        if (!lanes.childElementCount) for(let i=0;i<16;i++) lanes.appendChild(document.createElement('i'));
        [...lanes.children].forEach((el,i)=>el.classList.toggle('lit',i<width));
        text('bar40',bar ? bar+' MiB':'—');
        text('rebar40',test?.rebar==null?'ReBAR 未检测':test.rebar?'ReBAR 已开启':'ReBAR 未开启');
        text('gsp40','GSP 策略 ' + (test?.gsp || '未知'));
        text('int40',Number.isFinite(test?.int8)?test.int8.toFixed(2)+' TOPS':'—');
        text('fp40',Number.isFinite(test?.fp16)?test.fp16.toFixed(2)+' TFLOPS':'—');
        text('compute40',test?.compute==null?'算力未检测':test.compute?'算力通过':'算力未通过');
        document.getElementById('bench40').disabled=!allowed40Tool(false);
        document.getElementById('gen40').disabled=!allowed40Tool(true) || gen>=3;
        let note=report?.pending?'已安排单次启动，开机后再检查。':!report?.deviceKey?'等待匹配的 CMP 40HX。':
          gen>=3?'已测得 '+speed(gen,width)+'，无需重复请求。':'链路随负载变化，以检测时的实测值为准。';
        if(test) note=(test.compute==null?'算力数据不足':test.compute?'算力通过':'算力未通过')+
          ' · '+(test.gen ? '实测 '+speed(test.gen,test.width)+(test.gen<3?'，尚未达到 Gen3。':'。'):'链路未测得。');
        text('outcome40',report?.toolMessage || note);
      }
      async function run40Tool(pc) {
        const train=pc.action==='unlock.gen3';
        if(!allowed40Tool(train) || state.forty.deviceKey!==pc.payload.deviceKey)
          return showToast('设备状态已变化，请重新查询。','warn');
        const report=state.forty;
        state.writing40=true;
        report.diagnostic=null;
        report.toolMessage=train?'正在向驱动请求 Gen3，并回读链路…':'正在测试 INT8 与 FP16 算力…';
        renderUnlockPage();
        const reply=await sendCmd(pc.action,pc.payload,pc.triggerBtn);
        state.writing40=false;
        report.toolMessage='';
        if(!reply.ok || reply.data?.deviceKey!==report.deviceKey) {
          report.toolMessage=reply.error?.message || '未取得匹配的报告，请重新查询。';
          report.deviceKey=null;
          report.canInstall=false;
          report.reason='状态待复查，请重新查询。';
          report.link=null;
        } else if(train) {
          report.link=reply.data.link;
          if(!(report.link?.gen>=3))
            report.toolMessage=reply.data.accepted?'驱动请求已返回，尚未测得 Gen3。请再次查询。':'驱动未能完成请求，请核对启动记录、驱动和插槽。';
        } else report.diagnostic=reply.data.diagnostic;
        resetLatch();
        renderUnlockPage();
      }

      function queryForty() {
        if (state.querying40) return query40Task;
        if (state.writing40) return;
        const result=document.getElementById('query40Result');
        query40Error='';
        state.forty=null;
        state.querying40=true;
        result.textContent='正在查询 CMP 40HX…';
        renderUnlockPage();
        query40Task=sendCmd('unlock.query40',{},document.querySelector('#unlockToolRow [data-op=check]')).then(reply=>{
          state.querying40=false;
          state.forty=reply.ok ? reply.data : null;
          if (!state.forty) query40Error=reply.error?.message || '未收到设备信息，请重新查询。';
          result.textContent=state.forty?.result || query40Error;
          if(state.selectedUnlockCard==='40HX') renderUnlockPage();
        });
        return query40Task;
      }

      async function requestFortyUnlock(target) {
        if (!state.safetyCoverOpen || state.selectedUnlockCard!=='40HX' || state.preview || state.writing40) return;
        const request = ++intent40;
        if (unavailableReason()) {
          document.getElementById('unlockActionSummaryText').textContent='正在核对，请稍候…';
          await queryForty();
        }
        // 只允许最后一次点击继续。切页、合盖、换卡或进入其他操作均取消本次意图。
        if (request!==intent40 || state.currentPage!=='unlock' || !state.safetyCoverOpen ||
            state.selectedUnlockCard!=='40HX' || state.preview || state.writing40 || state.pendingConfirm) return;
        const reason=unavailableReason();
        if (!reason) return openDangerConfirmModal('unlock.install40',target);
        const dialog=document.getElementById('preflight40');
        document.getElementById('reason40').textContent=reason;
        document.getElementById('advice40').textContent=state.forty?.pending ?
          '如需取消本次安排，请关闭此窗口并选择「撤销与清理」。' :
          '本次没有写入引导。核对设备和系统状态后，可重新检测。';
        if (!dialog.open) dialog.showModal();
      }

      function applyUnlockCardLayout(card) {
        const is40 = card === '40HX';
        document.getElementById('unlockChannelsGrid').hidden = is40;
        document.getElementById('unlockToolRow').style.display = is40 ? 'flex' : 'none';
        document.querySelector('#view-unlock .header-actions').hidden = is40;
        document.getElementById('chainNodeUefi').closest('.card').hidden = is40;
        const btn = document.getElementById('btnUnlockInstall');
        document.getElementById('guide40').hidden = !is40;
        btn.dataset.action = 'modal.confirm';
        btn.dataset.confirmType = is40 ? 'unlock.install40' : 'unlock.install';
        const u=state.unlockState;
        document.getElementById('btnUnlockScan').disabled = !!state.preview;
        document.getElementById('btnUnlockRollback').disabled = state.preview || !u || ['Unknown','None'].includes(u.mode);
        btn.dataset.card = card;
        document.getElementById('unlockTriggerText').textContent = is40 ? '40HX 一键解锁' : '执行 ' + card + ' 解锁';
        document.getElementById('unlockLatchTitle').textContent = is40 ? '40HX · 单次解锁' + (firmware40Version() ? ' v' + firmware40Version() : '') : card + ' · 引导写入安全锁';
        document.getElementById('unlockActionSummaryText').textContent = is40 ?
          (state.forty?.reason || '请先查询状态，掀开保护盖后确认下次启动。') :
          '已选通道 ' + state.selectedUnlockChannel + '。掀开保护盖后确认引导写入。';
        setLatch(state.safetyCoverOpen);
      }

      function renderUnlockPage() {
        renderStateBanner('unlockStateBanner', state.unlockStatus, state.unlockError, state.selectedUnlockCard==='40HX'?'unlock.query40':'unlock.scan');

        document.querySelectorAll('#unlockCardTypeBar .seg-btn').forEach(btn => {
          btn.disabled=state.writing40;
          btn.classList.toggle('active', btn.dataset.card === state.selectedUnlockCard);
        });

        const u = state.unlockState;
        const modeTag = document.getElementById('unlockModeTag');
        const envFlags = document.getElementById('unlockEnvFlags');
        const detailTag = document.getElementById('unlockDetailTag');
        const channelsGrid = document.getElementById('unlockChannelsGrid');
        applyUnlockCardLayout(state.selectedUnlockCard);
        if (state.selectedUnlockCard === '40HX') {
          const report = state.forty;
          const busy = state.querying40 || state.writing40;
          renderMetrics40(report);
          modeTag.textContent = firmware40Version() && !state.preview ? 'EFI v' + firmware40Version() + ' · 已校验' : '仅检测';
          modeTag.className = 'tag accent';
          document.getElementById('remove40').disabled = busy || state.preview || !report?.canRemove || !report?.bootKey;
          document.getElementById('export40').disabled = busy || state.preview || !firmware40Version();
          document.querySelector('#unlockToolRow [data-op=check]').disabled = busy;
          const tag = document.getElementById('status40');
          tag.textContent=state.writing40?'正在处理':state.querying40?'检查中':report?.pending?'已安排下次启动':
            report?.canInstall?'可安排':report?.registered?'主板已登记':report?.knownEntry?'已留存引导项':report?'未就绪':'待检测';
          tag.className = 'tag ' + (report?.pending?'accent':report?.canInstall?'success':'');
          envFlags.innerHTML = '<span class="tag">'+(u?.isUefi==null?'引导未知':u.isUefi?'UEFI':'传统引导')+'</span>' +
            '<span class="tag">'+(u?.secureBoot==null?'安全启动未知':u.secureBoot?'安全启动已开启':'安全启动已关闭')+'</span>';
          return;
        }
        if (!u) return;

        if (u.mode === 'DirtyState') {
          const banner = document.getElementById('unlockStateBanner');
          if (banner) {
            banner.innerHTML = '<div class="state-box error"><div class="state-box-text"><strong>检测到引导异常中断：</strong><span>' +
              escapeHtml(u.detail || '上次引导注入未完整结束，请立即执行恢复官方引导或重新注入以修复引导链。') +
              '</span></div><button class="btn btn-danger" data-action="modal.confirm" data-confirm-type="unlock.rollback">立即修复/回滚</button></div>';
          }
        }

        if (modeTag) {
          modeTag.className = 'tag ' + (u.mode === 'DirtyState' ? 'danger' : (['None','Unknown'].includes(u.mode) ? '' : 'success'));
          modeTag.textContent = valOrUnknown(u.modeLabel || u.mode);
        }

        const boot = u.isUefi == null ? '引导未知' : u.isUefi ? 'UEFI' : '传统引导';
        const secure = '安全启动' + (u.secureBoot == null ? '未知' : u.secureBoot ? '开启' : '关闭');
        if (envFlags) {
          envFlags.innerHTML = '<span class="tag ' + (u.isUefi ? 'success' : '') + '">' + boot + '</span>' +
            '<span class="tag ' + (u.secureBoot == null ? '' : u.secureBoot ? 'danger' : 'success') + '">' + secure + '</span>';
        }

        if (detailTag) {
          detailTag.textContent = valOrUnknown(u.detail);
        }

        const channels = (u.channels || []).filter(ch => ['A','B'].includes(ch.id));

        if (channelsGrid) {
          channelsGrid.innerHTML = channels.map(ch => {
            const isSel = state.selectedUnlockChannel === ch.id;
            const statusPill = ch.installed
              ? '<span class="tag success">当前生效</span>'
              : (ch.available ? '<span class="tag">可用</span>' : '<span class="tag danger">不可用</span>');
            return '<div class="channel-card ' + (isSel ? 'active ' : '') + (!ch.available ? 'disabled' : '') + '" ' +
              'data-action="unlock.selectChannel" data-channel="' + escapeHtml(ch.id) + '" tabindex="0" role="button">' +
              '<div style="display:flex;justify-content:space-between;align-items:center;">' +
                '<strong style="font-size:12.5px;color:var(--text-main);">通道 ' + escapeHtml(ch.id) + '</strong>' +
                statusPill +
              '</div>' +
              '<div style="font-size:12.5px;font-weight:700;color:var(--accent);">' + escapeHtml(ch.label) + '</div>' +
            '</div>';
          }).join('');
        }

        const nodeUefi = document.getElementById('chainNodeUefi');
        const txtUefi = document.getElementById('chainTextUefi');
        const nodeEfi = document.getElementById('chainNodeEfi');
        const titleEfi = document.getElementById('chainTitleEfi');
        const txtEfi = document.getElementById('chainTextEfi');
        const nodeOs = document.getElementById('chainNodeOs');
        const txtOs = document.getElementById('chainTextOs');
        const arrow1 = document.getElementById('chainArrow1');
        const arrow2 = document.getElementById('chainArrow2');

        const isInstalled = u.mode === 'Mode1_DirectBoot' || u.mode === 'Mode2_UefiShell';
        const isDirty = u.mode === 'DirtyState';

        if (nodeUefi) nodeUefi.className = 'node-icon ' + (u.isUefi ? 'active' : '');
        if (txtUefi) txtUefi.textContent = boot + ' · ' + secure;

        if (nodeEfi) nodeEfi.className = 'node-icon ' + (isDirty ? 'warn' : (isInstalled ? 'active' : ''));
        if (titleEfi) titleEfi.textContent = '目标卡型 ' + state.selectedUnlockCard + ' · 通道 ' + state.selectedUnlockChannel;
        if (txtEfi) txtEfi.textContent = valOrUnknown(u.modeLabel);

        if (nodeOs) nodeOs.className = 'node-icon ' + (isInstalled ? 'active' : '');
        if (txtOs) txtOs.textContent = isInstalled ? '已检测到引导配置' : isDirty ? '引导状态异常' : u.mode==='Unknown' ? '尚未检测' : '未检测到解锁配置';

        if (arrow1) arrow1.classList.toggle('active', isInstalled);
        if (arrow2) arrow2.classList.toggle('active', isInstalled);
      }

      // 3. SPOOF PAGE RENDERER (DYNAMIC OPTGROUP + ARCH MATRIX + HOLOGRAPHIC STAGE)
      function renderSpoofModelsDropdown() {
        const selectEl = document.getElementById('spoofModelSelect');
        const countBadge = document.getElementById('spoofModelCountBadge');
        const recHint = document.getElementById('spoofRecommendedHint');
        const archGrid = document.getElementById('spoofArchMatrixGrid');
        if (!selectEl) return;

        const gpu = selectedSpoofGpu();
        const m = state.spoofModels && {
          groups: state.spoofModels.groups.filter(group => gpu && group.chip === gpu.chip),
          recommended: gpu && gpu.targetName
        };
        if (!m || !Array.isArray(m.groups) || m.groups.length === 0) {
          selectEl.innerHTML = '<option value="">请选择受支持的显卡</option>';
          if (countBadge) countBadge.textContent = '0 款可选';
          if (archGrid) archGrid.innerHTML = '<div class="state-box" style="grid-column:1/-1;"><div class="state-box-text">选择显卡后显示可用型号</div></div>';
          return;
        }

        let total = 0;
        const html = m.groups.map(grp => {
          const models = Array.isArray(grp.models) ? grp.models : [];
          total += models.length;
          if (models.length === 0) return '';
          const opts = models.map(modelName => {
            const isSel = modelName === state.selectedSpoofTarget;
            const recMark = (m.recommended && modelName === m.recommended) ? ' [推荐]' : '';
            return '<option value="' + escapeHtml(modelName) + '"' + (isSel ? ' selected' : '') + '>' +
              escapeHtml(modelName + recMark) + '</option>';
          }).join('');
          return '<optgroup label="' + escapeHtml(grp.label || grp.chip || '分组') + '">' + opts + '</optgroup>';
        }).join('');

        selectEl.innerHTML = html || '<option value="">无匹配型号</option>';
        if (selectEl.value && selectEl.value !== state.selectedSpoofTarget) {
          state.selectedSpoofTarget = selectEl.value;
        }
        if (countBadge) countBadge.textContent = '共 ' + total + ' 款型号';
        if (recHint) recHint.textContent = '推荐型号: ' + valOrUnknown(m.recommended);

        if (archGrid) {
          archGrid.innerHTML = m.groups.map(grp => {
            const cnt = Array.isArray(grp.models) ? grp.models.length : 0;
            return '<div class="matrix-item">' +
              '<div class="matrix-icon-box pass">' +
                '<svg class="svg-icon" viewBox="0 0 24 24"><rect class="svg-tone" x="5" y="5" width="14" height="14" rx="2.5"/><rect x="5" y="5" width="14" height="14" rx="2.5"/><rect x="9" y="9" width="6" height="6" rx="1"/></svg>' +
              '</div>' +
              '<div>' +
                '<div class="matrix-title">' + escapeHtml(valOrUnknown(grp.chip)) + ' 架构</div>' +
                '<div class="matrix-sub">' + cnt + ' 款型号</div>' +
              '</div>' +
            '</div>';
          }).join('');
        }
      }

      function renderSpoofPage() {
        renderStateBanner(
          'spoofStateBanner',
          state.spoofStatus,
          state.spoofError,
          'device.refresh',
          '未检测到可伪装的显卡槽位。',
          '重新扫描',
          'device.refresh'
        );

        const sp = state.spoofState;
        const gpus = sp && Array.isArray(sp.gpus) ? sp.gpus : [];
        const slotSelect = document.getElementById('spoofSlotSelect');

        if (slotSelect) {
          if (gpus.length === 0) {
            slotSelect.innerHTML = '<option value="0">未检测到显卡槽位</option>';
          } else {
            slotSelect.innerHTML = (gpus.length > 1 ? '<option value="-1">请明确选择目标显卡</option>' : '') + gpus.map(g =>
              '<option value="' + escapeHtml(g.slot) + '"' + (Number(g.slot) === Number(state.selectedSpoofSlot) ? ' selected' : '') + '>' +
                '槽位 #' + escapeHtml(g.slot) + ' · ' + escapeHtml(valOrUnknown(g.detectedModel)) +
              '</option>'
            ).join('');
          }
        }

        const currentGpu = selectedSpoofGpu();
        document.querySelectorAll('#view-spoof [data-confirm-type^="spoof."],#view-spoof [data-action="spoof.restore"]').forEach(el => el.disabled = !currentGpu);
        const statusBadge = document.getElementById('spoofCurrentStatusBadge');
        const tdDetected = document.getElementById('spoofTableDetected');
        const tdChip = document.getElementById('spoofTableChip');
        const tdCurDesc = document.getElementById('spoofTableCurrentDesc');
        const tdTarget = document.getElementById('spoofTableTargetName');
        const tdFlag = document.getElementById('spoofTableFlag');

        const srcTitle = document.getElementById('spoofStageSourceTitle');
        const srcSub = document.getElementById('spoofStageSourceSub');
        const tgtTitle = document.getElementById('spoofStageTargetTitle');
        const tgtSub = document.getElementById('spoofStageTargetSub');

        if (!currentGpu) {
          if (statusBadge) { statusBadge.className = 'tag'; statusBadge.textContent = '无数据'; }
          return;
        }

        const effectiveTarget = state.selectedSpoofTarget || currentGpu.targetName;

        if (statusBadge) {
          statusBadge.className = 'tag ' + (currentGpu.isSpoofed ? 'success' : '');
          statusBadge.textContent = currentGpu.isSpoofed ? '当前状态: 已伪装' : '当前状态: 原厂未伪装';
        }
        if (srcTitle) srcTitle.textContent = valOrUnknown(currentGpu.detectedModel) + ' (' + valOrUnknown(currentGpu.chip) + ')';
        if (srcSub) srcSub.textContent = '当前描述: ' + valOrUnknown(currentGpu.currentDesc);
        if (tgtTitle) tgtTitle.textContent = valOrUnknown(effectiveTarget);
        if (tgtSub) tgtSub.textContent = currentGpu.isSpoofed ? '当前已在注册表生效' : '点击应用后免重启热重载生效';

        if (tdDetected) tdDetected.textContent = valOrUnknown(currentGpu.detectedModel);
        if (tdChip) tdChip.textContent = valOrUnknown(currentGpu.chip);
        if (tdCurDesc) tdCurDesc.textContent = valOrUnknown(currentGpu.currentDesc);
        if (tdTarget) tdTarget.textContent = valOrUnknown(effectiveTarget);
        if (tdFlag) tdFlag.textContent = currentGpu.isSpoofed ? ('已伪装为 ' + valOrUnknown(currentGpu.currentDesc)) : '原厂默认';
      }

      // 4. POWER PAGE RENDERER
      function renderPowerPage() {
        renderStateBanner('powerStateBanner', state.powerStatus, state.powerError, 'device.refresh');

        const p = state.powerState;
        if (!p) return;

        /* 把当前档位写到 body，供显卡 3D 风扇等纯 CSS 效果读取：
           body[data-power-preset="sleep|adaptive|turbo"]
           特效只读这个标记调速，不在 JS 里写死转速。 */
        try {
          const preset = (p.preset === 'sleep' || p.preset === 'turbo') ? p.preset : 'adaptive';
          document.body.dataset.powerPreset = preset;
        } catch (e) { }

        const daemonTag = document.getElementById('powerDaemonStatusTag');
        const taskTag = document.getElementById('powerTaskStatusTag');
        const lastTrig = document.getElementById('powerLastTriggerTag');
        const idleInput = document.getElementById('powerIdleSecondsInput');
        const rangeTxt = document.getElementById('powerRangeSummaryText');
        const pstateTag = document.getElementById('powerCurrentPstateTag');

        if (daemonTag) {
          daemonTag.className = 'tag ' + (p.running ? 'success' : (p.enabled ? 'warning' : ''));
          daemonTag.textContent = '守护进程: ' + (p.running ? '运行中' : (p.enabled ? '已配置待命' : '已关闭'));
        }
        if (taskTag) {
          taskTag.className = 'tag ' + (p.taskInstalled ? 'accent' : '');
          taskTag.textContent = '计划任务: ' + (p.taskInstalled ? '已注册' : '未注册');
        }
        if (lastTrig) lastTrig.textContent = '最近触发: ' + valOrUnknown(p.lastTrigger);
        if (idleInput && document.activeElement !== idleInput && p.idleSeconds) {
          idleInput.value = p.idleSeconds;
        }
        if (pstateTag) {
          pstateTag.className = 'tag accent';
          pstateTag.textContent = '当前状态: ' + valOrUnknown(p.currentPstate);
        }

        const pr = p.powerRange || {};
        if (rangeTxt) {
          rangeTxt.textContent = '范围 ' + valOrUnknown(pr.min, 'W') + '~' + valOrUnknown(pr.max, 'W') + ' · 当前 ' + valOrUnknown(pr.current, 'W');
        }

        ['sleep', 'adaptive', 'turbo'].forEach(mode => {
          const card = document.getElementById('presetCard-' + mode);
          if (card) {
            card.classList.toggle('active', p.preset === mode);
            card.classList.toggle('turbo-mode', p.preset === 'turbo' && mode === 'turbo');
          }
        });

        const animStage = document.getElementById('powerAnimStage');
        const animBadgeTxt = document.getElementById('powerAnimBadgeText');
        const animTitle = document.getElementById('powerAnimTitle');
        const animSub = document.getElementById('powerAnimSub');
        const animDot = document.getElementById('powerAnimDot');
        const reactorVal = document.getElementById('powerReactorValText');
        const reactorSub = document.getElementById('powerReactorSubText');

        if (animStage) {
          const nextPreset = p.preset || 'adaptive';
          const presetChanged = !!state._lastPowerPreset && state._lastPowerPreset !== nextPreset;
          animStage.classList.remove('preset-sleep', 'preset-adaptive', 'preset-turbo');
          animStage.classList.add('preset-' + nextPreset);
          state._lastPowerPreset = nextPreset;
          /* 换挡时数字与文案做一次轻微滚动重排，避免生硬替换 */
          if (presetChanged) {
            const swapTargets = [
              animStage.querySelector('.turbo-data-readout'),
              animStage.querySelector('.anim-left')
            ];
            swapTargets.forEach(el => {
              if (!el) return;
              el.classList.remove('swapping');
              void el.offsetWidth;
              el.classList.add('swapping');
              window.setTimeout(() => el.classList.remove('swapping'), 460);
            });
          }
        }

        if (p.preset === 'turbo') {
          if (animDot) animDot.style.background = 'var(--danger)';
          if (animBadgeTxt) animBadgeTxt.textContent = '满血狂暴 · P0 极限超频聚变已激活';
          if (animTitle) animTitle.textContent = '全核高频释放 · 功耗上限解锁至 ' + valOrUnknown(pr.current || pr.max, 'W');
          if (reactorVal) reactorVal.textContent = valOrUnknown(pr.current || 320) + ' W';
          if (reactorSub) { reactorSub.textContent = '2100 MHz'; }
        } else if (p.preset === 'sleep') {
          if (animDot) animDot.style.background = 'var(--success)';
          if (animBadgeTxt) animBadgeTxt.textContent = '极致静音 · P8 冰封待机已锁定';
          if (animTitle) animTitle.textContent = '超低频静音待机 · 状态 ' + valOrUnknown(p.currentPstate);
          if (reactorVal) reactorVal.textContent = valOrUnknown(pr.current || 36.5) + ' W';
          if (reactorSub) { reactorSub.textContent = '310 MHz'; }
        } else {
          if (animDot) animDot.style.background = 'var(--accent)';
          if (animBadgeTxt) animBadgeTxt.textContent = '智能动态 · 空闲 ' + valOrUnknown(p.idleSeconds, '秒') + ' 自动切入 P8';
          if (animTitle) animTitle.textContent = '毫秒级自适应变频调度 · 状态 ' + valOrUnknown(p.currentPstate);
          if (reactorVal) reactorVal.textContent = valOrUnknown(pr.current || 148.5) + ' W';
          if (reactorSub) { reactorSub.textContent = '1710 MHz'; }
        }
        if (animSub) {
          animSub.textContent = '功耗下限 ' + valOrUnknown(pr.min, 'W') +
            ' / 默认 ' + valOrUnknown(pr.default, 'W') +
            ' / 最大 ' + valOrUnknown(pr.max, 'W') +
            ' / 当前设定 ' + valOrUnknown(pr.current, 'W');
        }
        if (typeof window.__ensurePowerAnimLoop === 'function') {
          window.__ensurePowerAnimLoop();
        }
      }

      function renderDlssPage() {
        renderStateBanner('dlssStateBanner', state.dlssStatus, state.dlssError, 'device.refresh');
      }

      function renderOverlayPage() {
        renderStateBanner('overlayStateBanner', state.overlayStatus, state.overlayError, 'device.refresh');

        const ov = state.overlayState;
        if (!ov) return;

        const badge = document.getElementById('overlayInstallBadge');
        const backupTag = document.getElementById('overlayBackupTag');
        const pathTxt = document.getElementById('overlayPathText');
        const grid = document.getElementById('overlayMatrixGrid');

        // HUD Preview Cards
        const altZBox = document.getElementById('overlayAltZIconBox');
        const altZSub = document.getElementById('overlayAltZSubText');
        const altZPill = document.getElementById('overlayAltZPill');
        const altRBox = document.getElementById('overlayAltRIconBox');
        const altRSub = document.getElementById('overlayAltRSubText');
        const altRPill = document.getElementById('overlayAltRPill');
        const cefHud = document.getElementById('overlayCefHudText');

        if (altZBox) altZBox.className = 'matrix-icon-box ' + (ov.altZReady ? 'pass' : 'warn');
        if (altZSub) altZSub.textContent = ov.altZReady ? '面板已解锁就绪' : '受白名单限制，请点击解除白名单';
        if (altZPill) {
          altZPill.className = 'tag ' + (ov.altZReady ? 'success' : 'warning');
          altZPill.textContent = ov.altZReady ? '已就绪' : '未解锁';
        }

        if (altRBox) altRBox.className = 'matrix-icon-box ' + (ov.altRReady ? 'pass' : 'warn');
        if (altRSub) altRSub.textContent = ov.altRReady ? '性能浮层已就绪' : '待解除白名单';
        if (altRPill) {
          altRPill.className = 'tag ' + (ov.altRReady ? 'success' : 'warning');
          altRPill.textContent = ov.altRReady ? '已就绪' : '未解锁';
        }
        if (cefHud) cefHud.textContent = valOrUnknown(ov.cefCacheSize);

        const nInst = document.getElementById('overlayNodeInstall');
        const nInstSub = document.getElementById('overlayNodeInstallSub');
        const nPatch = document.getElementById('overlayNodePatch');
        const nPatchSub = document.getElementById('overlayNodePatchSub');
        const nHud = document.getElementById('overlayNodeHud');
        const nHudSub = document.getElementById('overlayNodeHudSub');
        const arr1 = document.getElementById('overlayArrow1');
        const arr2 = document.getElementById('overlayArrow2');

        if (nInst) nInst.className = 'node-icon ' + (ov.nvAppInstalled ? 'active' : '');
        if (nInstSub) nInstSub.textContent = ov.nvAppInstalled ? '已安装' : '未安装';
        if (nPatch) nPatch.className = 'node-icon ' + (ov.patched ? 'active' : 'warn');
        if (nPatchSub) nPatchSub.textContent = ov.patched ? '已解除限制' : '未解锁';
        if (nHud) nHud.className = 'node-icon ' + ((ov.altRReady && ov.altZReady) ? 'active' : '');
        if (nHudSub) nHudSub.textContent = (ov.altRReady && ov.altZReady) ? '已就绪' : '待解锁';
        if (arr1) arr1.classList.toggle('active', !!ov.nvAppInstalled);
        if (arr2) arr2.classList.toggle('active', !!ov.patched);

        if (badge) {
          badge.className = 'tag ' + (ov.nvAppInstalled ? 'success' : 'danger');
          badge.textContent = ov.nvAppInstalled ? 'NVIDIA App 已安装' : '未检测到 NVIDIA App';
        }
        if (backupTag) {
          backupTag.className = 'tag ' + (ov.backupExists ? 'accent' : '');
          backupTag.textContent = '备份: ' + (ov.backupExists ? '完好' : '无');
        }
        if (pathTxt) {
          pathTxt.textContent = valOrUnknown(ov.nvAppPath);
        }
        if (grid) {
          const items = [
            { title: '白名单补丁', sub: ov.patched ? '已注入' : '未注入', tone: ov.patched ? 'pass' : 'warn' },
            { title: '原始文件备份', sub: ov.backupExists ? '支持一键还原' : '无备份', tone: ov.backupExists ? 'pass' : 'warn' },
            { title: '浏览器缓存', sub: valOrUnknown(ov.cefCacheSize), tone: 'pass' },
            { title: 'Alt+R 性能浮层', sub: ov.altRReady ? '可用' : '未解锁', tone: ov.altRReady ? 'pass' : 'warn' },
            { title: 'Alt+Z 覆盖面板', sub: ov.altZReady ? '可用' : '未解锁', tone: ov.altZReady ? 'pass' : 'warn' }
          ];
          grid.innerHTML = items.map(c =>
            '<div class="matrix-item">' +
              '<div class="matrix-icon-box ' + c.tone + '">' +
                '<svg class="svg-icon" viewBox="0 0 24 24"><circle class="svg-tone" cx="12" cy="12" r="8.5"/><path d="M5.5 12.5l4.5 4.5L19 7.5"/></svg>' +
              '</div>' +
              '<div>' +
                '<div class="matrix-title">' + escapeHtml(c.title) + '</div>' +
                '<div class="matrix-sub">' + escapeHtml(c.sub) + '</div>' +
              '</div>' +
            '</div>'
          ).join('');
        }
      }

      // 7. DUALGPU PAGE RENDERER (ENRICHED 4-CARD SUMMARY + CASO TOPOLOGY + TABLE)
      function renderDualPage() {
        renderStateBanner('dualStateBanner', state.dualStatus, state.dualError, 'dual.scanGames');

        const dl = state.dualState;
        if (!dl) return;

        /* 磁盘选择器：由宿主的 dual.state.drives 填充。
           用户可指定只扫某个盘，默认「全部磁盘」。 */
        try {
          const driveSel = document.getElementById('dualScanDrive');
          if (driveSel && Array.isArray(dl.drives) && dl.drives.length > 0) {
            const keep = driveSel.value;
            driveSel.innerHTML = '<option value="">全部磁盘</option>' +
              dl.drives.map(function (d) {
                const label = d.label ? ' ' + d.label : '';
                return '<option value="' + escapeHtml(d.letter) + '">' +
                  escapeHtml(d.letter + label + ' · ' + d.freeGB + 'GB 可用') + '</option>';
              }).join('');
            if (keep) driveSel.value = keep;
          }
        } catch (e) { }

        // 4-Card Summary
        const icRender = document.getElementById('dualCardIconRender');
        const txRender = document.getElementById('dualCardTextRender');
        const sbRender = document.getElementById('dualCardSubRender');

        const icDisp = document.getElementById('dualCardIconDisplay');
        const txDisp = document.getElementById('dualCardTextDisplay');
        const sbDisp = document.getElementById('dualCardSubDisplay');

        const icHags = document.getElementById('dualCardIconHags');
        const txHags = document.getElementById('dualCardTextHags');

        const icVirt = document.getElementById('dualCardIconVirtual');
        const txVirt = document.getElementById('dualCardTextVirtual');
        const sbVirt = document.getElementById('dualCardSubVirtual');

        if (icRender) icRender.className = 'matrix-icon-box ' + (dl.hasRenderGpu ? 'pass' : 'danger');
        if (txRender) txRender.textContent = dl.hasRenderGpu ? valOrUnknown(dl.renderGpuName) : '未检测到';
        if (sbRender) sbRender.textContent = valOrUnknown(dl.renderGpuPciId);

        if (icDisp) icDisp.className = 'matrix-icon-box ' + (dl.hasDisplayGpu ? 'pass' : 'warn');
        if (txDisp) txDisp.textContent = dl.hasDisplayGpu ? valOrUnknown(dl.displayGpuName) : '未检测到';
        if (sbDisp) sbDisp.textContent = valOrUnknown(dl.displayGpuPciId);

        if (icHags) icHags.className = 'matrix-icon-box ' + (dl.hagsActive ? 'pass' : 'warn');
        if (txHags) txHags.textContent = dl.hagsActive ? '已开启' : '未开启';

        if (icVirt) icVirt.className = 'matrix-icon-box ' + (dl.hasVirtualGpu ? 'pass' : '');
        if (txVirt) txVirt.textContent = dl.hasVirtualGpu ? valOrUnknown(dl.virtualGpuName) : '未挂载';
        if (sbVirt) sbVirt.textContent = '已绑定 ' + valOrUnknown(dl.boundGamesCount, ' 款');

        const hagsBadge = document.getElementById('dualHagsBadge');
        const rName = document.getElementById('dualRenderGpuName');
        const rPci = document.getElementById('dualRenderGpuPci');
        const dName = document.getElementById('dualDisplayGpuName');
        const dPci = document.getElementById('dualDisplayGpuPci');
        const vInfo = document.getElementById('dualVirtualGpuInfo');
        const cntBadge = document.getElementById('dualBoundCountBadge');
        const listEl = document.getElementById('dualBoundListContainer');

        if (hagsBadge) {
          hagsBadge.className = 'tag ' + (dl.hagsActive ? 'success' : 'warning');
          hagsBadge.textContent = 'HAGS: ' + (dl.hagsActive ? '已开启' : '未开启');
        }
        if (rName) rName.textContent = dl.hasRenderGpu ? valOrUnknown(dl.renderGpuName) : '未检测到';
        if (rPci) rPci.textContent = valOrUnknown(dl.renderGpuPciId);
        if (dName) dName.textContent = dl.hasDisplayGpu ? valOrUnknown(dl.displayGpuName) : '未检测到';
        if (dPci) dPci.textContent = valOrUnknown(dl.displayGpuPciId);
        if (vInfo) vInfo.textContent = dl.hasVirtualGpu ? valOrUnknown(dl.virtualGpuName) : '直连输出';
        if (cntBadge) cntBadge.textContent = '共 ' + valOrUnknown(dl.boundGamesCount, ' 款');

        if (!listEl) return;
        const apps = Array.isArray(dl.boundApps) ? dl.boundApps : [];
        if (apps.length === 0) {
          listEl.innerHTML = '<div class="state-box"><div class="state-box-text">暂无绑定游戏</div>' +
            '<button class="btn btn-primary" data-action="dual.scanGames">扫描常见游戏</button></div>';
          return;
        }

        listEl.innerHTML = '<table class="data-table"><thead><tr><th title="name">程序名</th><th title="exePath">路径</th><th title="addedAt">添加日期</th><th>操作</th></tr></thead><tbody>' +
          apps.map(app =>
            '<tr>' +
              '<td><strong>' + escapeHtml(valOrUnknown(app.name)) + '</strong></td>' +
              '<td>' + escapeHtml(valOrUnknown(app.exePath)) + '</td>' +
              '<td>' + escapeHtml(valOrUnknown(app.addedAt)) + '</td>' +
              '<td><button class="btn btn-secondary" data-action="dual.unbind" data-exe-path="' + escapeHtml(valOrUnknown(app.exePath)) + '" style="padding:2px 10px;font-size:12px;">解绑</button></td>' +
            '</tr>'
          ).join('') +
          '</tbody></table>';
      }

      // 8. MAINTENANCE PAGE RENDERER (ENRICHED WAL STORAGE SUMMARY + KIND FILTER + TIMELINE)
      function renderMaintenancePage() {
        if (state.maintenanceStatus === 'error') {
          renderStateBanner('maintenanceStateBanner', 'error', state.maintenanceError, 'device.refresh');
        } else {
          const b = document.getElementById('maintenanceStateBanner');
          if (b) b.innerHTML = '';
        }

        const allList = state.snapshots || [];
        const filterKind = state.snapshotFilterKind || 'all';
        const list = filterKind === 'all' ? allList : allList.filter(i => i.kind === filterKind);

        const cntBadge = document.getElementById('snapshotCountBadge');
        const storageTag = document.getElementById('maintenanceStorageSummaryTag');
        const container = document.getElementById('snapshotTimelineContainer');

        const totalBytes = allList.reduce((acc, i) => acc + (Number(i.sizeBytes) || 0), 0);
        if (storageTag) {
          storageTag.textContent = allList.length + ' 个 (' + (totalBytes / 1024).toFixed(0) + ' KB)';
        }
        if (cntBadge) {
          cntBadge.className = 'tag ' + (list.length > 0 ? 'accent' : '');
          cntBadge.textContent = list.length + ' / ' + allList.length;
        }
        if (!container) return;

        if (state.maintenanceStatus === 'loading') {
          container.innerHTML = '<div class="skeleton-line" style="height:48px;"></div>';
          return;
        }

        if (allList.length === 0) {
          container.innerHTML = '<div class="state-box">' +
            '<div class="state-box-text">暂无快照</div>' +
            '<button class="btn btn-primary" data-action="snapshot.create">创建快照</button>' +
          '</div>';
          return;
        }

        if (list.length === 0) {
          container.innerHTML = '<div class="state-box"><div class="state-box-text">该分类暂无快照</div></div>';
          return;
        }

        const kindMap = { auto: '自动', factory: '出厂', manual: '手动' };
        container.innerHTML = list.map(item => {
          const kb = item.sizeBytes ? (Number(item.sizeBytes) / 1024).toFixed(0) + ' KB' : '--';
          const kLabel = kindMap[item.kind] || item.kind;
          return '<div class="timeline-item" title="' + escapeHtml(valOrUnknown(item.id)) + '">' +
            '<div>' +
              '<div class="timeline-time">' + escapeHtml(valOrUnknown(item.createdAt)) + '</div>' +
              '<div class="timeline-title">' + escapeHtml(valOrUnknown(item.label)) + '</div>' +
              '<div class="timeline-sub">' + escapeHtml(kLabel) + ' · ' + escapeHtml(kb) + '</div>' +
            '</div>' +
            '<div style="display:flex;gap:8px;">' +
              '<button class="btn btn-secondary" data-action="modal.confirm" data-confirm-type="snapshot.restore" data-snapshot-id="' + escapeHtml(item.id) + '">回滚</button>' +
              '<button class="btn btn-danger" data-action="snapshot.delete" data-snapshot-id="' + escapeHtml(item.id) + '">删除</button>' +
            '</div>' +
          '</div>';
        }).join('');
      }

      // 9. LOGS PAGE RENDERER (ENRICHED 4-CARD TELEMETRY COUNTERS + STREAM VIEWER)
      function renderLogsPage(isAppendOnly) {
        renderStateBanner('logsStateBanner', state.logsStatus, state.logsError, 'logs.loadMore');

        const box = document.getElementById('logStreamBox');
        const cntTxt = document.getElementById('logsCountText');

        // Update 4-Card Live Counters
        const statAll = document.getElementById('logsStatAll');
        const statAudit = document.getElementById('logsStatAudit');
        const statWarn = document.getElementById('logsStatWarn');
        const statError = document.getElementById('logsStatError');
        const allLogs = state.logsList || [];

        if (statAll) statAll.textContent = String(allLogs.length);
        if (statAudit) statAudit.textContent = String(allLogs.filter(x => x.level === 'audit').length);
        if (statWarn) statWarn.textContent = String(allLogs.filter(x => x.level === 'warn').length);
        if (statError) statError.textContent = String(allLogs.filter(x => x.level === 'error').length);

        const lvlFilter = state.logsFilterLevel;
        const kw = (state.logsSearchKeyword || '').trim().toLowerCase();

        /* 筛选结果存到 state.filteredLogs：渲染和「复制」共用同一份，
           避免两处各写一遍过滤逻辑，出现「看到的」和「复制到的」不一致。 */
        const filtered = allLogs.filter(item => {
          if (lvlFilter !== 'all' && item.level !== lvlFilter) return false;
          if (kw && !(String(item.text || '').toLowerCase().includes(kw) || String(item.at || '').toLowerCase().includes(kw))) return false;
          return true;
        });
        state.filteredLogs = filtered;

        if (!box) return;

        if (cntTxt) {
          cntTxt.textContent = '当前显示 ' + filtered.length + ' 条 / 总计缓存 ' + allLogs.length + ' 条';
        }

        if (filtered.length === 0) {
          box.innerHTML = '<div class="state-box" style="margin:auto;"><div class="state-box-text">当前过滤条件下暂无日志记录。</div></div>';
          return;
        }

        box.innerHTML = filtered.map(item =>
          '<div class="log-row">' +
            '<span class="log-time">[' + escapeHtml(valOrUnknown(item.at)) + ']</span>' +
            '<span class="log-lvl ' + escapeHtml(item.level || 'info') + '">' + escapeHtml(item.level || 'info') + '</span>' +
            '<span class="log-txt">' + escapeHtml(item.text || '') + '</span>' +
          '</div>'
        ).join('');

        if (state.logsAutoScroll || !isAppendOnly) {
          box.scrollTop = box.scrollHeight;
        }
      }

      // 更新流程共用桌面端的签名清单和已校验包。自动检查永远不会自行下载或退出。
      const updateEl = id => document.getElementById(id);
      const releaseDialog = updateEl('releaseDialog');
      const platforms = { github:'GitHub', gitee:'Gitee', gitcode:'GitCode', auto:'自动选线' };
      const flow = { phase:'idle', checked:false, scheduled:false, prompted:'', error:'', cancelled:false };
      function canInstall(u) {
        return !state.preview && u?.hasUpdate === true && u.signed === true && !!u.latestVersion && !!u.sha256;
      }
      function releaseText(raw) {
        // 发行说明来自网络，只渲染纯文本。完整的摘要在校验详情中展示。
        return (raw || '').replace(/\r/g, '').split('\n')
          .filter(s => !/^(##\s+90HX Studio|EXE SHA-256\s|下载 HX-Toolbox-v)/i.test(s.trim()))
          .map(s => s.replace(/\[([^\]]+)\]\(https?:\/\/[^)]+\)/g,'$1').replace(/\*\*|\x60/g,'')
            .replace(/^#+\s+/, '').replace(/^[-*]\s+/, '•  '))
          .join('\n').replace(/\n{3,}/g, '\n\n').trim();
      }
      function megabytes(n) { return (n/1048576).toFixed(1) + ' MB'; }
      function offerWhenIdle(version) {
        const u = state.updateState;
        if (!canInstall(u) || version !== u.latestVersion || flow.prompted === version) return;
        if (flow.phase !== 'idle' || state.safetyCoverOpen || motionPaused || isWindowMinimized || isPageHidden ||
            document.querySelector('dialog[open], #actionModal.open, .hx-select-menu.is-open, #globalBusyBar.active') ||
            document.activeElement?.matches('input,textarea,[contenteditable=true]') ||
            [...pendingCmds.values()].some(x => /^(unlock|factory|dlss|spoof|overlay|dual|snapshot|power)\./.test(x.action))) {
          setTimeout(() => offerWhenIdle(version), 800);
          return;
        }
        flow.prompted = version;
        renderUpdatePage();
        releaseDialog.showModal();
      }
      function scheduleUpdate() {
        if (flow.scheduled || !hasHost || state.preview) return;
        flow.scheduled = true;
        setTimeout(function start() {
          if (state.preview || flow.checked) return;
          if (flow.phase !== 'idle') { setTimeout(start, 800); return; }
          checkRelease();
        }, 4500);
      }
      async function checkRelease() {
        if (flow.phase !== 'idle' || releaseDialog.open) return;
        closeAllHxSelects();
        flow.checked = true;
        flow.phase = 'checking';
        flow.error = '';
        renderUpdatePage();
        const result = await sendCmd('update.check', {});
        flow.phase = 'idle';
        if (!result.ok) flow.error = result.error?.message || '连接更新源超时，请稍后重试。';
        renderUpdatePage();
        if (result.ok && canInstall(state.updateState)) offerWhenIdle(state.updateState.latestVersion);
      }
      function renderDownload(prg) {
        const total = prg.totalBytes || state.updateState?.size || 0;
        const received = prg.readBytes || 0;
        const pct = total ? Math.min(100, Math.round(received * 100 / total)) : prg.percent;
        const progress = updateEl('releaseProgress').querySelector('progress');
        if (pct >= 0) progress.value = pct;
        else progress.removeAttribute('value');
        updateEl('releasePercent').textContent = pct >= 0 ? pct + '%' : '';
        updateEl('releaseBytes').textContent = megabytes(received) + (total ? ' / ' + megabytes(total) : '');
        if (received && received === total && !flow.cancelled) updateEl('releaseTitle').textContent = '正在校验安装包';
      }
      async function installRelease() {
        const u = state.updateState;
        if (flow.phase !== 'idle' || !canInstall(u)) return;
        const target = { version:u.latestVersion, sha256:u.sha256 };
        flow.prompted = target.version;
        flow.cancelled = false;
        flow.error = '';
        flow.phase = u.verified ? 'applying' : 'downloading';
        renderDownload({percent:0});
        renderUpdatePage();
        if (!releaseDialog.open) releaseDialog.showModal();
        try {
          if (!u.verified) {
            const result = await sendCmd('update.download', target);
            if (flow.cancelled || result.error?.code === 'CANCELLED') { releaseDialog.close(); return; }
            if (!result.ok) throw Error(result.error?.message || '未能下载更新，请切换线路后重试。');
          }
          const current = state.updateState;
          if (!canInstall(current) || !current.verified || current.latestVersion !== target.version || current.sha256 !== target.sha256)
            throw Error('未收到匹配的安装包校验结果，请重新检查更新。');
          flow.phase = 'applying';
          renderUpdatePage();
          const result = await sendCmd('update.apply', target);
          if (!result.ok || !result.data?.restarting) throw Error(result.error?.message || '未能启动安装，请重试。');
          flow.phase = 'restarting';
        } catch (e) {
          flow.error = e.message;
        } finally {
          if (flow.phase !== 'restarting') flow.phase = 'idle';
          renderUpdatePage();
        }
      }
      updateEl('btnUpdateApply').addEventListener('click', installRelease);
      updateEl('releaseGo').addEventListener('click', installRelease);
      updateEl('releaseLater').addEventListener('click', () => {
        if (flow.phase === 'idle') releaseDialog.close();
        else if (flow.phase === 'downloading' && !flow.cancelled) {
          flow.cancelled = true;
          renderUpdatePage();
          sendCmd('update.cancel', {});
        }
      });
      releaseDialog.addEventListener('cancel', e => { if (flow.phase !== 'idle') e.preventDefault(); });
      updateEl('releaseRoute').addEventListener('click', () => {
        releaseDialog.close();
        switchPage('update');
        document.querySelector('#sourceWrap .hx-select-trigger')?.focus();
      });
      updateEl('cfgUpdateSource').addEventListener('change', async e => {
        if (flow.phase !== 'idle') { applySettingsState(); return; }
        flow.phase = 'saving';
        renderUpdatePage();
        const result = await sendCmd('settings.save', {updateSource:e.target.value});
        if (!result.ok) applySettingsState();
        flow.phase = 'idle';
        renderUpdatePage();
      });
      function renderUpdatePage() {
        const u = state.updateState || {};
        const busy = flow.phase !== 'idle';
        const checking = flow.phase === 'checking';
        const downloading = flow.phase === 'downloading';
        const installing = flow.phase === 'applying' || flow.phase === 'restarting';
        const ready = canInstall(u);
        const cur = u.currentVersion || state.appVersion;
        const latest = u.latestVersion;
        const route = platforms[state.settingsState?.updateSource || 'auto'];
        const notes = releaseText(u.releaseNotes);
        const checkTime = u.checkedAt ? [u.checkedAt, platforms[u.origin], u.fromMirror ? '镜像可能有延迟' : ''].filter(Boolean).join(' · ') : '';
        updateEl('updateCurrentVerText').textContent = cur ? 'v' + cur : '';
        updateEl('updateHasUpdateBadge').textContent = checking ? '正在检查更新…' :
          flow.error && !ready ? '检查未完成' : !u.checkedAt ? (state.preview ? '只读预览' : '尚未检查') :
          u.hasUpdate ? '发现新版本 v' + latest : u.fromMirror ? '镜像未发现新版' :
          latest === cur ? '已是最新版本' : '本机版本较新';
        updateEl('feedInfo').textContent = checking ? '正在获取版本信息，你可以继续使用工具箱。' :
          flow.error || (state.preview ? '预览版仅支持检查版本。' : u.hasUpdate && !ready ? '清单签名无效或已过期，已停止更新。' :
          ready ? (u.verified ? '安装包已校验' : '清单签名有效') + ' · 安装后将重启工具箱' :
          checkTime || '启动后自动检查，发现新版本时提醒你。');
        updateEl('btnUpdateCheck').disabled = busy;
        updateEl('btnUpdateCheck').textContent = checking ? '检查中…' : '重新检查';
        updateEl('btnUpdateApply').hidden = !ready;
        updateEl('btnUpdateApply').disabled = !ready || busy;
        updateEl('btnUpdateApply').textContent = u.verified ? '安装并重启' : '更新并重启';
        updateEl('releaseDot').hidden = !ready;
        updateEl('sourceWrap').inert = busy;
        updateEl('updateLatestVerText').textContent = latest ? 'v' + latest : '';
        updateEl('updateReleaseNotesBox').textContent = notes || (checking ? '正在获取版本说明…' : '暂无版本说明。');
        updateEl('releaseDetails').hidden = !u.assetName;
        updateEl('manifestStatus').textContent = [u.assetName, u.signed ? '清单签名有效' : '仅查询版本',
          u.verified ? '安装包已校验' : '', checkTime].filter(Boolean).join(' · ');
        updateEl('updateSha256Text').textContent = u.sha256 ? 'SHA-256  ' + u.sha256 : '';
        updateEl('releaseVersion').textContent = '90HX Studio  ·  当前版本 v' + cur;
        updateEl('releaseTitle').textContent = downloading ? (flow.cancelled ? '正在取消…' : '正在下载更新') :
          installing ? (flow.phase === 'restarting' ? '正在重启工具箱' : '正在准备安装') :
          flow.error ? '更新未完成' : '发现新版本 v' + latest;
        updateEl('releaseMeta').textContent = [u.verified ? '安装包已校验' : '清单签名有效',
          u.size ? megabytes(u.size) : '', u.verified && u.source ? platforms[u.source] : route].filter(Boolean).join('  ·  ');
        const content = notes || '此版本未提供更新说明。';
        if (updateEl('releaseNotes').textContent !== content) {
          updateEl('releaseNotes').textContent = content;
          updateEl('releaseNotes').scrollTop = 0;
        }
        updateEl('releaseProgress').hidden = !downloading;
        updateEl('releaseHint').textContent = flow.error || (installing ? '请保持窗口打开，工具箱即将重启。' :
          downloading ? '下载完成后将自动校验并重启工具箱。' : '更新会备份当前版本并重启工具箱，不会重启电脑。');
        updateEl('releaseHint').classList.toggle('failed', !!flow.error);
        updateEl('releaseRoute').hidden = busy || !!u.verified;
        updateEl('releaseLater').disabled = downloading && flow.cancelled;
        updateEl('releaseLater').hidden = installing;
        updateEl('releaseLater').textContent = downloading ? '取消下载' : '稍后';
        updateEl('releaseGo').hidden = busy;
        updateEl('releaseGo').disabled = busy || !ready;
        updateEl('releaseGo').textContent = flow.error ? '重试更新' : u.verified ? '安装并重启' : '更新并重启';
      }

      /* =======================================================================
         SECTION 6: MODAL, NAVIGATION, KEYBOARD & EVENT DELEGATION
         ======================================================================= */
      const pcsDialog = document.getElementById('pcs2Dialog');
      const pcsLaunch = document.getElementById('pcs2Launch');
      const pcsHint = document.getElementById('pcs2Hint');
      const pcsDefaultHint = pcsHint.textContent;
      pcsLaunch.addEventListener('click', () => {
        pcsHint.textContent = pcsDefaultHint;
        pcsDialog.querySelector('header img').src = pcsLaunch.querySelector('img').src;
        pcsDialog.showModal();
      });
      pcsDialog.querySelector('.pcs-close').addEventListener('click', () => pcsDialog.close());
      pcsDialog.addEventListener('click', e => {
        if (e.target !== pcsDialog) return;
        const r = pcsDialog.getBoundingClientRect();
        if (e.clientX < r.left || e.clientX > r.right || e.clientY < r.top || e.clientY > r.bottom) pcsDialog.close();
      });
      function renderPcs2(sources) {
        const list = document.getElementById('pcs2List');
        const template = document.getElementById('pcs2Source');
        list.replaceChildren();
        for (const { key, name, code } of sources) {
          const row = template.content.firstElementChild.cloneNode(true);
          row.dataset.source = key;
          row.querySelector('strong').textContent = name;
          const value = row.querySelector('code');
          value.textContent = code;
          const copy = row.querySelector('.pcs-copy');
          copy.setAttribute('aria-label', '复制' + name + '提取码');
          copy.addEventListener('click', async () => {
            try {
              await navigator.clipboard.writeText(code);
              pcsHint.textContent = '已复制' + name + '提取码 ' + code;
            } catch {
              const selection = window.getSelection();
              selection.selectAllChildren(value);
              pcsHint.textContent = '请按 Ctrl+C 复制选中的提取码。';
            }
          });
          const open = row.querySelector('.pcs-open');
          open.setAttribute('aria-label', '打开' + name);
          open.addEventListener('click', async () => {
            const response = await sendCmd('about.open', { key }, open);
            if (!response.ok) pcsHint.textContent = name + '打开失败，请检查默认浏览器。';
          });
          list.appendChild(row);
        }
        pcsLaunch.hidden = !sources.length;
      }

      function renderAbout(data) {
        document.getElementById('aboutVersion').textContent = 'v' + data.version;
        for (const id of ['authorFace', 'groupFace4', 'groupFace5']) {
          if (!data[id]) continue;
          const img = document.getElementById(id);
          if (img.src === data[id] && img.naturalWidth) continue;
          img.onload = () => { img.hidden = false; };
          img.onerror = () => { img.hidden = true; };
          img.src = data[id];
        }
        for (const link of document.querySelectorAll('#aboutRepos .about-repo')) {
          const repo = data.repos.find(item => item.key === link.dataset.key);
          if (repo) link.dataset.tip = repo.url;
        }
      }
      function resumeAnimations() {
        if (isPageHidden || motionPaused || isWindowMinimized) return;
        if (state.currentPage === 'device') {
          window.__resumeTilt?.();
          renderSensorsSection();
        }
        if (state.currentPage === 'power') window.__ensurePowerAnimLoop?.();
      }
      function switchPage(pageId) {
        if (pageId !== state.currentPage) resetLatch();
        if (pageId === 'about') sendCmd('about.load', {});

        state.currentPage = pageId;
        document.querySelectorAll('.view-panel').forEach(panel => {
          panel.classList.toggle('active', panel.id === 'view-' + pageId);
        });
        document.querySelectorAll('#sidebarNavList .nav-item').forEach(btn => {
          const isActive = btn.dataset.page === pageId;
          btn.classList.toggle('active', isActive);
          if (isActive) {
            btn.classList.remove('is-popping');
            void btn.offsetWidth; // 强制重排，让每次点击都能重放图标回弹
            btn.classList.add('is-popping');
            window.setTimeout(() => btn.classList.remove('is-popping'), 480);
          }
        });
        if (pageId === 'power' && typeof window.__ensurePowerAnimLoop === 'function') {
          window.__ensurePowerAnimLoop();
        }
        /* 更新页的下载源下拉：用缓存的 settings.state 再兜一次，
           覆盖「事件早到」「页面重渲染」两种情况，写入逻辑只有 applySettingsState 一处。 */
        if (pageId === 'update') applySettingsState();
        resumeAnimations();
      }

      function applyThemeVisual(theme) {
        state.theme = theme;
        document.body.classList.remove('theme-dark', 'theme-light');
        document.body.classList.add('theme-' + theme);
        if (isPerfLow) document.body.classList.add('perf-low');
        const lbl = document.getElementById('themeBtnLabel');
        if (lbl) lbl.textContent = theme === 'light' ? '极简白昼' : '曜石黑夜';
        const edTag = document.getElementById('gpu3dEditionTag');
        const plateTxt = document.getElementById('gpu3dPlateText');
        if (edTag) edTag.textContent = theme === 'light' ? 'WHITE FROST 3X' : 'OBSIDIAN 3X';
        if (plateTxt) plateTxt.textContent = theme === 'light' ? '90HX STUDIO · FROST' : '90HX STUDIO · GOLD';
      }

      function togglePerfLowMode() {
        isPerfLow = !isPerfLow;
        resumeAnimations();
        perfLowManual = true;   // 用户主动选择，禁止自动改回去
        document.body.classList.toggle('perf-low', isPerfLow);
        const btn = document.getElementById('btnTogglePerfLow');
        const lbl = document.getElementById('perfLowBtnLabel');
        if (btn) btn.classList.toggle('active', isPerfLow);
        if (lbl) lbl.textContent = isPerfLow ? '低功耗已开' : '标准动效';
        showToast(isPerfLow ? '已开启低功耗渲染模式' : '已恢复标准动效模式', 'info');
      }

      /* RESET 输入草稿：误按 Esc 关掉弹窗不该把已经手打的内容清掉，
         下次打开原样还回来；只有点「取消」或执行完成才丢弃。 */
      let resetConfirmDraft = '';

      // Custom Confirmation Modal (Section 6.2: what changes, impact, reversible, reboot, plus RESET input)
      function openDangerConfirmModal(confirmType, triggerEl) {
        const modal = document.getElementById('actionModal');
        const titleEl = document.getElementById('modalTitle');
        const chgEl = document.getElementById('modalWhatChanges');
        const impEl = document.getElementById('modalWhatImpacts');
        const revEl = document.getElementById('modalReversible');
        const rebEl = document.getElementById('modalNeedReboot');
        const resetWrap = document.getElementById('modalResetInputWrap');
        const resetInput = document.getElementById('modalResetConfirmInput');
        const confirmBtn = document.getElementById('modalConfirmBtn');

        if (!modal) return;
        const gpu = selectedSpoofGpu();
        if (confirmType?.startsWith('spoof.') && !gpu) return showToast('请先选择已识别的 CMP 显卡', 'warn');
        resetWrap.style.display = 'none';
        if (resetInput) resetInput.value = resetConfirmDraft;
        if (confirmBtn) confirmBtn.disabled = false;

        if (confirmType==='unlock.gen3' || confirmType==='unlock.bench40') {
          const train=confirmType==='unlock.gen3';
          if(!allowed40Tool(train)) return;
          titleEl.textContent=train?'请求 PCIe Gen3':'运行 40HX 算力诊断';
          chgEl.textContent=state.forty.result+'。'+(train?'向 NVIDIA 驱动请求当前会话的 Gen3 链路。':'运行官方 CUDA 测试并读取 PCIe、BAR1 和 GSP 策略。');
          impEl.textContent=train?'链路切换可能短暂黑屏或导致驱动重置，请先停止 GPU 任务并保存工作。':'会短时增加 GPU 负载，并临时挂载 EFI 系统分区读取信息。';
          revEl.textContent=train?'不注册登录任务，不改持久驱动策略。重启或驱动重置可能使链路回落。':'不改写启动项、GSP 或 ReBAR 策略。';
          rebEl.textContent='不自动重启。';
          state.pendingConfirm={action:confirmType,payload:{cardType:'40HX',intent:train?'request-gen3':'cuda-check',
            deviceKey:state.forty.deviceKey},triggerBtn:triggerEl};
        } else if (confirmType === 'unlock.install40' || confirmType === 'unlock.remove40') {
          const remove = confirmType === 'unlock.remove40';
          const report = state.forty;
          if (state.selectedUnlockCard!=='40HX' || state.preview || !report || state.writing40 || state.querying40) return;
          if (remove ? !report.canRemove : (!state.safetyCoverOpen || unavailableReason())) return;
          titleEl.textContent = remove ? '撤销并清理 40HX 单次引导' : '确认 40HX 单次解锁';
          chgEl.textContent = remove ? (report.registered ?
            '撤销本工具的单次安排并清理已核验的固件。主板列表中的 ' + report.bootName + ' 会保留，清理后此项无可用固件。' :
            '仅移除本工具安排的 40HX 启动项和摘要匹配的固件。') :
            report.result + '。将 EFI v' + firmware40Version() + ' 写入系统分区，' +
            (report.registered ? '复用已核对的 ' : '使用 ') + report.bootName + '，下次启动尝试算力、PCIe Gen3 和光追解锁。';
          impEl.textContent = remove ? '不删除其他工具的文件或启动项。' :
            '未通过实卡验证，可能黑屏、驱动报错或无法启动。请先备份并准备系统恢复介质，确认已开启 Above 4G Decoding。';
          revEl.textContent = remove ? '如需再次使用，请重新查询状态。' :
            '保留原默认启动顺序。关机前可撤销，显卡设置快照不能恢复引导。';
          rebEl.textContent = remove ? '本次清理不会自动重启。' :
            '请完全关机再开机，本程序不会自动重启。仅安排一次，不保证算力或链路速度。';
          state.pendingConfirm = {action:confirmType,payload:{cardType:'40HX',intent:remove?'remove-owned':'next-boot',
              bootKey:report.bootKey,deviceKey:remove?'':report.deviceKey},triggerBtn:triggerEl};
        } else if (confirmType === 'unlock.install') {
          if (unavailableReason()) return showToast(unavailableReason(),'warn');
          if (!state.safetyCoverOpen) {
            showToast('请先点击掀开红黑斜纹机械安全保护盖！', 'warn');
            return;
          }
          if (state.selectedUnlockCard !== '90HX' || !['A','B'].includes(state.selectedUnlockChannel)) return;
          const payload = { cardType: '90HX', channel: state.selectedUnlockChannel };
          titleEl.textContent = '确认执行固件引导注入';
          chgEl.textContent = '针对卡型 [' + payload.cardType + '] 执行通道 [' + payload.channel + '] 引导载荷部署与 BCD 引导项配置。';
          impEl.textContent = '解除 PCIe 链路代数与计算模式限制；若引导配置异常将触发 BCD 备份回退。';
          revEl.textContent = '请先备份系统。驱动快照无法恢复引导。';
          rebEl.textContent = '是（引导层修改需重启系统后在 UEFI 阶段生效）。';
          state.pendingConfirm = { action: 'unlock.install', payload: payload, triggerBtn: triggerEl };
        } else if (confirmType === 'unlock.rollback') {
          if (state.selectedUnlockCard!=='90HX') return;
          const payload = { cardType: state.selectedUnlockCard };
          titleEl.textContent = '确认恢复官方引导';
          chgEl.textContent = '移除卡型 [' + payload.cardType + '] 的自定义 EFI 引导载荷，恢复 Windows 原始 bootmgfw.efi 引导链。';
          impEl.textContent = '重启后显卡将回到未解锁前的原厂默认 PCIe 状态。';
          revEl.textContent = '可再次执行引导注入重新开启。';
          rebEl.textContent = '是（重启后生效）。';
          state.pendingConfirm = { action: 'unlock.rollback', payload: payload, triggerBtn: triggerEl };
        } else if (confirmType === 'spoof.apply') {
          const targetName = (document.getElementById('spoofModelSelect') || {}).value || state.selectedSpoofTarget;
          if (!targetName) {
            showToast('请先选择目标伪装型号', 'warn');
            return;
          }
          const payload = { gpuSlot: Number(gpu.slot), deviceKey: gpu.key, targetName };
          titleEl.textContent = '确认修改显卡显示名';
          chgEl.textContent = gpu.detectedModel + ' · ' + valOrUnknown(gpu.bus) + ' → ' + targetName;
          impEl.textContent = '仅修改选中设备的驱动显示名和适配器描述，硬件身份保持不变。';
          revEl.textContent = '建议先创建快照，以便完整还原原始值。';
          rebEl.textContent = '部分软件需重新启动才能看到新名称。';
          state.pendingConfirm = { action: 'spoof.apply', payload: payload, triggerBtn: triggerEl };
        } else if (confirmType === 'snapshot.restore') {
          const snapId = triggerEl.dataset.snapshotId || '';
          titleEl.textContent = '确认回滚系统快照';
          chgEl.textContent = '将显卡驱动属性恢复至快照 [' + snapId + '] 备份时的完整状态。';
          impEl.textContent = '仅还原快照内有设备标识的驱动属性。系统引导将保持原样。';
          revEl.textContent = '建议回滚前先创建当前状态快照以便双向切换。';
          rebEl.textContent = '部分驱动属性需要重启后生效。';
          state.pendingConfirm = { action: 'snapshot.restore', payload: { snapshotId: snapId }, triggerBtn: triggerEl };
        } else if (confirmType === 'dlss.remove') {
          const gameDir = ((document.getElementById('dlssGameDirInput') || {}).value || '').trim();
          titleEl.textContent = '确认移除 DLSS 补丁';
          if (!gameDir) return showToast('请先选择旧版游戏目录', 'warn');
          chgEl.textContent = '将 [' + gameDir + '] 内旧版记录的代理与帧生成运行库移至同目录的 HX-Backup 备份文件夹。';
          impEl.textContent = '仅停用有部署记录的组件。未记录的游戏文件和其他模组保持原样。';
          revEl.textContent = '退出游戏后可将备份中的文件移回原位置。备份路径见审计日志。';
          rebEl.textContent = '否（重启游戏即可生效）。';
          state.pendingConfirm = { action: 'dlss.remove', payload: { gameDir: gameDir }, triggerBtn: triggerEl };
        } else if (confirmType === 'overlay.restore') {
          titleEl.textContent = '确认还原游戏覆盖配置';
          chgEl.textContent = '使用备份文件还原 NVIDIA App 原始组件配置。';
          impEl.textContent = '还原后未伪装矿卡可能无法直接呼出 Alt+Z / Alt+R 覆盖面板。';
          revEl.textContent = '可随时再次点击 [解除覆盖白名单]。';
          rebEl.textContent = '否（重启 NVIDIA App 即可生效）。';
          state.pendingConfirm = { action: 'overlay.restore', payload: {}, triggerBtn: triggerEl };
        } else if (confirmType === 'factory.reset') {
          titleEl.textContent = '确认重置设备设置';
          chgEl.textContent = '恢复当前已识别的 CMP 显卡显示名，并移除本软件的旧节能计划任务。';
          impEl.textContent = '此操作影响在场的 CMP 显卡，系统引导及其备份保持不变。';
          revEl.textContent = '不可直接撤销（除非手动重新配置各项功能）。';
          rebEl.textContent = '是（重置完成后强烈建议重启系统）。';
          resetWrap.style.display = 'block';
          const resetDraft = resetInput ? resetInput.value.trim() : '';
          if (confirmBtn) confirmBtn.disabled = resetDraft !== 'RESET';
          state.pendingConfirm = { action: 'factory.reset', payload: { confirmText: resetDraft }, triggerBtn: triggerEl };
        } else if (confirmType === 'logs.clear') {
          const cached = (state.logsList || []).length;
          titleEl.textContent = '确认清空全部日志';
          chgEl.textContent = '删除日志目录下的全部记录文件，并清空当前已加载的 ' + cached + ' 条日志缓存。';
          impEl.textContent = '解锁、伪装、回滚等历史审计痕迹一并消失，事后无法追溯问题发生过什么。';
          revEl.textContent = '不可恢复（日志文件不进回收站，也没有备份副本）。';
          rebEl.textContent = '否（删除后立即生效）。';
          state.pendingConfirm = { action: 'logs.clear', payload: {}, triggerBtn: triggerEl };
        } else if (confirmType === 'snapshot.delete') {
          const snapId = (triggerEl && triggerEl.dataset) ? (triggerEl.dataset.snapshotId || '') : '';
          titleEl.textContent = '确认删除该还原点';
          chgEl.textContent = '从快照清单中永久删除还原点 [' + (snapId || '未指定') + ']，连同它记录的驱动属性。';
          impEl.textContent = '删除后无法再回滚到这个还原点记录的状态；其它快照不受影响。';
          revEl.textContent = '不可直接撤销（重新创建快照记住的是「当前」状态，不是当时状态）。';
          rebEl.textContent = '否（删除后立即生效）。';
          state.pendingConfirm = { action: 'snapshot.delete', payload: { snapshotId: snapId }, triggerBtn: triggerEl };
        } else if (confirmType === 'spoof.restore') {
          const slot = Number(state.selectedSpoofSlot) || 0;
          titleEl.textContent = '确认恢复出厂显卡型号';
          chgEl.textContent = '把槽位 #' + slot + ' 的驱动类注册表项 DriverDesc 改回出厂型号名，清掉当前的伪装值。';
          impEl.textContent = '设备管理器与游戏会按原厂型号重新识别，针对伪装型号调好的覆盖/插帧配置可能失效。';
          revEl.textContent = '可重新选择目标型号再次应用伪装。';
          rebEl.textContent = '是（出厂型号名需重启系统后才完全生效）。';
          state.pendingConfirm = { action: 'spoof.restore', payload: { gpuSlot: slot, deviceKey: gpu.key }, triggerBtn: triggerEl };
        }

        modal.classList.add('open');
        if (confirmType === 'factory.reset' && resetInput) {
          setTimeout(() => resetInput.focus(), 50);
        }
      }

      /* reason 决定 RESET 输入的去留：
         'cancel' 用户主动取消 → 清空；'escape' 误按 Esc → 保留草稿；'execute' 执行完成后清空。 */
      function closeDangerModal(reason) {
        const modal = document.getElementById('actionModal');
        const resetInput = document.getElementById('modalResetConfirmInput');
        if (modal) modal.classList.remove('open');
        resetLatch();
        state.pendingConfirm = null;
        if (reason === 'cancel' || reason === 'execute') {
          resetConfirmDraft = '';
          if (resetInput) resetInput.value = '';
        } else if (resetInput) {
          resetConfirmDraft = resetInput.value;
        }
      }

      // Input listener for factory.reset 'RESET' verification
      const resetInputEl = document.getElementById('modalResetConfirmInput');
      if (resetInputEl) {
        resetInputEl.addEventListener('input', () => {
          const btn = document.getElementById('modalConfirmBtn');
          resetConfirmDraft = resetInputEl.value;
          if (state.pendingConfirm && state.pendingConfirm.action === 'factory.reset') {
            const match = resetInputEl.value.trim() === 'RESET';
            if (btn) btn.disabled = !match;
            state.pendingConfirm.payload.confirmText = resetInputEl.value.trim();
          }
        });
      }

      // -----------------------------------------------------------------------
      // CUSTOM SELECT ENHANCER
      // 原生 <select> 的弹出层由系统绘制，CSS 无法主题化；
      // 这里把它替换成自绘面板，仍然写回 select.value 并派发 change 事件，
      // 因此所有既有 [data-action-change] 逻辑保持不变。
      // -----------------------------------------------------------------------
      const hxSelectActive = { wrap: null };

      function closeAllHxSelects(except) {
        document.querySelectorAll('.hx-select.open').forEach(wrap => {
          if (wrap === except) return;
          wrap.classList.remove('open');
          if (wrap.__hxMenu) wrap.__hxMenu.classList.remove('is-open');
        });
        if (!except) hxSelectActive.wrap = null;
      }

      function positionHxSelectMenu(wrap) {
        const trigger = wrap.querySelector('.hx-select-trigger');
        const menu = wrap.__hxMenu;
        if (!trigger || !menu) return;
        const r = trigger.getBoundingClientRect();
        const vh = window.innerHeight;
        const below = vh - r.bottom - 14;
        const above = r.top - 14;
        const openUp = below < 190 && above > below;
        menu.style.left = Math.round(r.left) + 'px';
        menu.style.width = Math.round(r.width) + 'px';
        if (openUp) {
          menu.style.top = 'auto';
          menu.style.bottom = Math.round(vh - r.top + 6) + 'px';
          menu.style.maxHeight = Math.max(130, Math.min(268, above)) + 'px';
        } else {
          menu.style.bottom = 'auto';
          menu.style.top = Math.round(r.bottom + 6) + 'px';
          menu.style.maxHeight = Math.max(130, Math.min(268, below)) + 'px';
        }
      }

      function buildHxSelectMenu(wrap) {
        const sel = wrap.querySelector('select');
        const menu = wrap.__hxMenu;
        const trigger = wrap.querySelector('.hx-select-trigger');
        if (!sel || !menu || !trigger) return;
        const frag = document.createDocumentFragment();
        const opts = Array.prototype.slice.call(sel.options);
        if (!opts.length) {
          const empty = document.createElement('div');
          empty.className = 'hx-select-empty';
          empty.textContent = '暂无可选项';
          frag.appendChild(empty);
        } else {
          opts.forEach((opt, i) => {
            const item = document.createElement('div');
            item.className = 'hx-select-option' + (i === sel.selectedIndex ? ' is-selected' : '');
            item.textContent = opt.textContent;
            item.dataset.hxIndex = String(i);
            frag.appendChild(item);
          });
        }
        menu.innerHTML = '';
        menu.appendChild(frag);

        const cur = sel.options[sel.selectedIndex];
        const valEl = trigger.querySelector('.hx-select-value');
        if (valEl) valEl.textContent = cur ? cur.textContent : '—';
      }

      function openHxSelect(wrap) {
        closeAllHxSelects(wrap);
        buildHxSelectMenu(wrap);
        if (wrap.__hxMenu) wrap.__hxMenu.classList.add('is-open');
        wrap.classList.add('open');
        positionHxSelectMenu(wrap);
        hxSelectActive.wrap = wrap;
        const cur = wrap.__hxMenu && wrap.__hxMenu.querySelector('.is-selected');
        if (cur && cur.scrollIntoView) cur.scrollIntoView({ block: 'nearest' });
      }

      function enhanceHxSelect(sel) {
        if (!sel || sel.dataset.hxEnhanced === '1') return;
        sel.dataset.hxEnhanced = '1';

        const wrap = document.createElement('div');
        wrap.className = 'hx-select';
        /* 继承原 select 上的宽度约束，避免布局跳变 */
        if (sel.style.maxWidth) wrap.style.maxWidth = sel.style.maxWidth;
        if (sel.id === 'deviceSelector') wrap.style.maxWidth = '300px';
        if (sel.style.flex) wrap.style.flex = sel.style.flex;
        if (sel.style.width && sel.style.width !== '100%') wrap.style.width = sel.style.width;

        sel.parentNode.insertBefore(wrap, sel);
        wrap.appendChild(sel);
        sel.classList.add('hx-select-native');
        /* 原生 select 被 CSS 压成 1px 透明元素后仍然能 Tab 到，焦点会停在看不见的地方；
           交互已经由下面的 trigger 按钮接管，所以把它从 Tab 序里摘掉。 */
        sel.setAttribute('tabindex', '-1');

        const trigger = document.createElement('button');
        trigger.type = 'button';
        trigger.className = 'hx-select-trigger';
        trigger.setAttribute('aria-haspopup', 'listbox');
        trigger.innerHTML = '<span class="hx-select-value"></span>' +
          '<svg class="hx-select-caret" viewBox="0 0 24 24" aria-hidden="true"><path d="M6 9l6 6 6-6"/></svg>';
        wrap.appendChild(trigger);

        const menu = document.createElement('div');
        menu.className = 'hx-select-menu';
        menu.setAttribute('role', 'listbox');
        document.body.appendChild(menu);
        wrap.__hxMenu = menu;

        trigger.addEventListener('click', (e) => {
          e.preventDefault();
          e.stopPropagation();
          if (wrap.classList.contains('open')) closeAllHxSelects();
          else openHxSelect(wrap);
        });

        menu.addEventListener('click', (e) => {
          const item = e.target.closest('.hx-select-option');
          if (!item) return;
          const idx = Number(item.dataset.hxIndex);
          if (Number.isNaN(idx)) return;
          sel.selectedIndex = idx;
          buildHxSelectMenu(wrap);
          closeAllHxSelects();
          sel.dispatchEvent(new Event('change', { bubbles: true }));
        });

        /* 脚本重建 <option> 时同步面板与显示值 */
        const mo = new MutationObserver(() => buildHxSelectMenu(wrap));
        mo.observe(sel, { childList: true, subtree: true, characterData: true });

        buildHxSelectMenu(wrap);
      }

      function enhanceAllHxSelects() {
        document.querySelectorAll('select.select-input').forEach(enhanceHxSelect);
      }

      /* 兜底：任何隐藏但仍可聚焦的下拉都摘出 Tab 序。
         只看元素自身（hidden 属性 / 内联隐藏 / 自身 display:none），
         不能用祖先的状态判断——未激活的页面整块 display:none，那样会把正常下拉也误伤。 */
      function markHiddenSelectsUntabbable() {
        document.querySelectorAll('select').forEach(function (sel) {
          if (sel.getAttribute('tabindex') === '-1') return;
          let ownDisplay = '';
          try { ownDisplay = window.getComputedStyle(sel).display; } catch (e) { }
          if (sel.hidden || sel.style.display === 'none' || sel.style.visibility === 'hidden' || ownDisplay === 'none') {
            sel.setAttribute('tabindex', '-1');
          }
        });
      }

      document.addEventListener('click', (e) => {
        if (e.target.closest('.hx-select') || e.target.closest('.hx-select-menu')) return;
        closeAllHxSelects();
      }, true);
      document.addEventListener('keydown', (e) => {
        if (e.key === 'Escape') closeAllHxSelects();
      });
      window.addEventListener('scroll', (e) => {
        /* 下拉面板自身的滚动不能触发关闭 */
        const t = e.target;
        if (t && t.nodeType === 1 && t.closest && t.closest('.hx-select-menu')) return;
        closeAllHxSelects();
      }, true);
      window.addEventListener('resize', () => closeAllHxSelects());
      window.addEventListener('blur', () => closeAllHxSelects());

      enhanceAllHxSelects();
      markHiddenSelectsUntabbable();
      window.__enhanceHxSelects = enhanceAllHxSelects;

      // Global Delegated Click Handler for [data-action]
      document.addEventListener('click', (e) => {
        const target = e.target.closest('[data-action]');
        if (!target || target.disabled) return;
        const action = target.dataset.action;

        /* 动态节能已暂停：后端同样拒绝这两个动作，这里先拦一道并说明原因，
           否则用户点了没反应会以为界面卡住。power.disable 保留可用，
           用于清理已经留在显卡上的旧设置。 */
        if (action === 'power.enable' || action === 'power.setPreset') {
          showToast('动态节能已暂停：近期多位用户反馈会导致风扇不转，本版本不接受新设置', 'warn');
          return;
        }

        switch (action) {
          case 'about.open':
            sendCmd('about.open', { key: target.dataset.key }, target);
            break;
          case 'about.copy':
            navigator.clipboard.writeText(document.getElementById(target.dataset.field).textContent)
              .then(() => showToast('已复制', 'success'), () => showToast('请手动复制号码', 'warn'));
            break;
          case 'nav.switch': {
            const navPage = target.dataset.page;
            if (navPage) switchPage(navPage);
            /* 进入日志页时主动拉一次：宿主不推 logs.append，
               不查的话日志页永远是空的。 */
            if (navPage === 'logs') {
              sendCmd('logs.query', { offset: 0, limit: 200, level: state.logsFilterLevel }, target);
            }
            break;
          }
          case 'ui.toggleTheme': {
            const nextTheme = state.theme === 'dark' ? 'light' : 'dark';
            applyThemeVisual(nextTheme);
            sendCmd('theme.set', { theme: nextTheme });
            break;
          }
          case 'theme.set': {
            const t = target.dataset.theme === 'light' ? 'light' : 'dark';
            applyThemeVisual(t);
            sendCmd('theme.set', { theme: t });
            break;
          }
          case 'ui.togglePerfLow':
            togglePerfLowMode();
            break;
          case 'ui.toggle3dExplode': {
            const card = document.getElementById('gpu3dCard');
            const stage = document.getElementById('gpu3dStage');
            const banner = document.getElementById('deviceHeroBanner');
            const lbl = document.getElementById('btnHeroExplodeLabel');
            if (card) {
              const isExp = card.classList.toggle('exploded');
              if (stage) stage.classList.toggle('is-exploded', isExp);
              if (banner) banner.classList.toggle('hero-exploded', isExp);
              if (lbl) lbl.textContent = isExp ? '合拢显卡模型' : '拆解透视图';
              showToast(isExp ? '已展开 6 大核心模组工程拆解图（支持鼠标 3D 追踪环视）' : '已合拢 3D 显卡标准结构', 'info');
            }
            break;
          }
          case 'ui.toggleSafetyCover':
            setLatch(!state.safetyCoverOpen);
            break;
          case 'unlock.export40':
            if (state.selectedUnlockCard!=='40HX' || state.preview || state.writing40 || !firmware40Version()) break;
            resetLatch();
            sendCmd('unlock.export40', {}, target);
            break;
          case 'unlock.query40':
            if(state.selectedUnlockCard==='40HX') {
              state.unlockError=null;
              state.unlockStatus='ready';
              queryForty();
            }
            break;
          case 'unlock.selectCard': {
            const card = target.dataset.card;
            if (!['90HX', '40HX'].includes(card)) break;
            resetLatch();
            state.selectedUnlockCard = card;
            if(card==='40HX') queryForty();
            state.unlockError = null;
            state.unlockStatus = card==='40HX' || state.unlockState ? 'ready' : 'loading';
            renderUnlockPage();
            break;
          }
          case 'unlock.selectChannel':
            if (target.classList.contains('disabled')) return;
            resetLatch();
            state.selectedUnlockChannel = target.dataset.channel || 'A';
            renderUnlockPage();
            break;
          case 'forty.close':
          case 'forty.retry':
            document.getElementById('preflight40').close();
            if (target.dataset.action==='forty.retry') requestFortyUnlock(document.getElementById('btnUnlockInstall'));
            break;
          case 'modal.confirm':
            if (target.dataset.confirmType==='unlock.install40') requestFortyUnlock(target);
            else openDangerConfirmModal(target.dataset.confirmType, target);
            break;
          case 'modal.close':
            /* 只有点「取消」才算用户放弃，才清空 RESET 输入 */
            closeDangerModal('cancel');
            break;
          case 'banner.dismiss':
            hideStateBanner(target.dataset.banner || '');
            break;
          case 'modal.execute':
            if (state.pendingConfirm) {
              const pc = state.pendingConfirm;
              if (pc.action === 'factory.reset' && pc.payload.confirmText !== 'RESET') {
                showToast('请手动输入大写 RESET 后再确认', 'error');
                return;
              }
              if(pc.action==='unlock.gen3' || pc.action==='unlock.bench40') {
                closeDangerModal('execute');
                run40Tool(pc);
                break;
              }
              if(pc.action==='unlock.install40' || pc.action==='unlock.remove40') {
                const valid=state.selectedUnlockCard==='40HX' && !state.preview && !state.querying40 && !state.writing40 &&
                  !!pc.payload.bootKey && pc.payload.bootKey===state.forty?.bootKey &&
                  (pc.action==='unlock.install40' ? state.safetyCoverOpen && !unavailableReason() &&
                   pc.payload.deviceKey===state.forty?.deviceKey : state.forty?.canRemove);
                closeDangerModal('execute');
                if(!valid) return showToast('状态已变化，请重新检测','warn');
                state.writing40=true;
                state.forty=null;
                renderUnlockPage();
                sendCmd(pc.action,pc.payload,pc.triggerBtn).then(reply=>{
                  state.writing40=false;
                  if(reply.ok) { state.unlockError=null; state.unlockStatus='ready'; }
                  queryForty();
                });
                break;
              }
              closeDangerModal('execute');
              sendCmd(pc.action, pc.payload, pc.triggerBtn);
            }
            break;
          case 'update.check':
            checkRelease();
            break;
          case 'device.refresh':
          case 'unlock.scan':
          case 'power.disable':
            // 这些各自发自己的 action，不能共用一个 sendCmd
            sendCmd(action, {}, target);
            break;
          case 'dual.scanGames': {
            // 只有扫描游戏需要带盘符参数
            const driveSel = document.getElementById('dualScanDrive');
            sendCmd('dual.scanGames', { drive: driveSel ? driveSel.value : '' }, target);
            break;
          }
          case 'overlay.unlock':
          case 'overlay.cleanCache':
            // 这两个必须单独走自己的 action，不能落到上面的个案里
            sendCmd(action, {}, target);
            break;
          case 'logs.clear':
            // 清空日志不可恢复，先走二次确认，确认后才发命令
            openDangerConfirmModal('logs.clear', target);
            break;
          case 'factory.reset':
            // 出厂重置不可撤销且需手输 RESET，先开确认弹窗，确认后才发命令
            openDangerConfirmModal('factory.reset', target);
            break;
          case 'logs.export':
          case 'window.min':
          case 'window.max':
          case 'window.close':
            sendCmd(action, {}, target);
            break;
          case 'spoof.restore':
            // 改回出厂型号需要重启，且会覆盖当前伪装，先确认
            openDangerConfirmModal('spoof.restore', target);
            break;
          case 'power.enable': {
            const sec = parseInt((document.getElementById('powerIdleSecondsInput') || {}).value, 10) || 8;
            sendCmd('power.enable', { idleSeconds: sec }, target);
            break;
          }
          case 'power.setPreset': {
            const preset = target.dataset.preset || 'adaptive';
            /* 单选：先把整组卡片清一遍再只点亮当前这张。
               只靠 renderPowerPage 刷新的话，宿主回执慢一步就会两张同时亮。 */
            document.querySelectorAll('.power-preset-card').forEach(function (card) {
              const on = card === target;
              card.classList.toggle('active', on);
              card.classList.toggle('turbo-mode', on && preset === 'turbo');
            });
            if (state.powerState) {
              state.powerState.preset = preset;
              renderPowerPage();
            }
            sendCmd('power.setPreset', { preset: preset });
            break;
          }
          case 'dialog.browse': {
            const kind = target.dataset.browseKind || 'dir';
            state.lastBrowseTargetId = target.dataset.browseTarget || '';
            sendCmd('dialog.browse', { kind: kind }, target);
            break;
          }
          case 'dual.bind': {
            const exePath = ((document.getElementById('dualBindExeInput') || {}).value || '').trim();
            if (!exePath) {
              showToast('请先输入或选择要绑定的程序 .exe 路径', 'warn');
              return;
            }
            sendCmd('dual.bind', { exePath: exePath }, target);
            break;
          }
          case 'dual.unbind': {
            const exePath = target.dataset.exePath || '';
            sendCmd('dual.unbind', { exePath: exePath }, target);
            break;
          }
          case 'snapshot.create': {
            const labelInput = document.getElementById('snapshotLabelInput');
            const label = (labelInput && labelInput.value.trim()) ? labelInput.value.trim() : '手动创建系统快照';
            if (labelInput) labelInput.value = '';
            sendCmd('snapshot.create', { label: label }, target);
            break;
          }
          case 'snapshot.delete': {
            // 删除还原点不可逆，先确认再发命令
            openDangerConfirmModal('snapshot.delete', target);
            break;
          }
          case 'snapshot.filterKind': {
            state.snapshotFilterKind = target.dataset.kind || 'all';
            target.parentElement.querySelectorAll('.seg-btn').forEach(b => {
              b.classList.toggle('active', b === target);
            });
            renderMaintenancePage();
            break;
          }
          case 'logs.filterLevel': {
            state.logsFilterLevel = target.dataset.level || 'all';
            const bar = document.getElementById('logsFilterBar');
            if (bar) {
              bar.querySelectorAll('.seg-btn').forEach(b => {
                b.classList.toggle('active', b.dataset.level === state.logsFilterLevel);
              });
            }
            renderLogsPage();
            break;
          }
          case 'logs.loadMore':
            sendCmd('logs.query', { offset: state.logsList.length, limit: 100, level: state.logsFilterLevel }, target);
            break;
          case 'logs.scrollToBottom': {
            state.logsAutoScroll = true;
            const resumeBtn = document.getElementById('btnLogsResumeScroll');
            if (resumeBtn) resumeBtn.style.display = 'none';
            const box = document.getElementById('logStreamBox');
            if (box) box.scrollTop = box.scrollHeight;
            break;
          }
          case 'logs.copy': {
            // 复制「当前筛选结果」，与界面显示的列表保持一致（不再复制全量缓存）
            const rows = state.filteredLogs || [];
            if (!rows.length) {
              showToast('当前筛选结果为空，没有可复制的日志', 'warn');
              break;
            }
            const text = rows.map(i => '[' + i.at + '] [' + (i.level || 'info').toUpperCase() + '] ' + i.text).join('\n');
            if (navigator.clipboard && navigator.clipboard.writeText) {
              navigator.clipboard.writeText(text).then(() => showToast('已复制 ' + rows.length + ' 条（当前筛选）', 'success'));
            } else {
              showToast('已准备 ' + rows.length + ' 条日志文本（当前筛选）', 'info');
            }
            break;
          }
        }
      });

      // Delegated Change Handler for Select Elements
      document.addEventListener('change', (e) => {
        const target = e.target.closest('[data-action-change]');
        if (!target) return;
        const act = target.dataset.actionChange;
        if (act === 'device.select') {
          sendCmd('device.select', { deviceKey: target.value }).then(r => {
            if (!r.ok) {
              target.value = state.deviceSnapshot?.gpu?.key || '';
              if (target.parentElement.__hxMenu) buildHxSelectMenu(target.parentElement);
            }
          });
        } else if (act === 'spoof.selectSlot') {
          state.selectedSpoofSlot = Number(target.value);
          state.selectedSpoofTarget = selectedSpoofGpu()?.targetName || '';
          renderSpoofModelsDropdown();
          renderSpoofPage();
        } else if (act === 'spoof.selectModel') {
          state.selectedSpoofTarget = target.value;
          renderSpoofPage();
        }
      });

      // Logs search & scroll listener (stop auto-scroll when user scrolls up)
      const logsSearchEl = document.getElementById('logsSearchInput');
      if (logsSearchEl) {
        logsSearchEl.addEventListener('input', () => {
          state.logsSearchKeyword = logsSearchEl.value;
          renderLogsPage();
        });
      }
      const logBoxEl = document.getElementById('logStreamBox');
      if (logBoxEl) {
        logBoxEl.addEventListener('scroll', () => {
          const nearBottom = (logBoxEl.scrollHeight - logBoxEl.scrollTop - logBoxEl.clientHeight) < 28;
          state.logsAutoScroll = nearBottom;
          const resumeBtn = document.getElementById('btnLogsResumeScroll');
          if (resumeBtn) resumeBtn.style.display = nearBottom ? 'none' : 'inline-flex';
          if (logBoxEl.scrollTop === 0 && state.logsList.length >= 10) {
            sendCmd('logs.query', { offset: state.logsList.length, limit: 100, level: state.logsFilterLevel });
          }
        });
      }

      // Keyboard Shortcuts (Section 6.4: Esc closes modal, Ctrl+F focuses log search, Enter on role="button")
      document.addEventListener('keydown', (e) => {
        if (pcsDialog.open || releaseDialog.open || document.getElementById('preflight40').open) return;
        if (e.key === 'Escape') {
          /* Esc 只是收起弹窗，不丢已输入的内容（见 closeDangerModal 的 reason） */
          closeDangerModal('escape');
        } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
          if (state.currentPage === 'logs') {
            e.preventDefault();
            const searchInput = document.getElementById('logsSearchInput');
            if (searchInput) searchInput.focus();
          }
        } else if (e.key === 'Enter' || e.key === ' ') {
          const active = document.activeElement;
          if (active && active.getAttribute('role') === 'button' && active.dataset.action) {
            e.preventDefault();
            active.click();
          }
        }
      });

      // Visibility state listener (Section 7 requirement: pause rAF when hidden)
      document.addEventListener('visibilitychange', () => {
        isPageHidden = document.visibilityState === 'hidden';
        resumeAnimations();
      });

      // 3D GPU Card Continuous 16s Orbit (-24deg..-6deg, 12deg..2deg) — no inline transform jump on explode
      (function init3dTilt() {
        const stage = document.getElementById('gpu3dStage');
        const card = document.getElementById('gpu3dCard');
        const glare = document.getElementById('gpuMouseGlare');
        if (!stage || !card) return;

        let isHovering = false;
        let mouseNX = 0, mouseNY = 0;
        let curRY = -18, curRX = 8, curRZ = -1, curScale = 1, curLiftY = 0;
        let orbitPhase = -0.75;
        let lastTs = performance.now();
        /* 帧率采样 */
        let perfFrames = 0, perfAccumMs = 0;
        let scheduled = false;
        function schedule3d() {
          if (scheduled) return;
          scheduled = true;
          requestAnimationFrame(now => { scheduled = false; tick3d(now); });
        }
        window.__resumeTilt = schedule3d;

        stage.addEventListener('mouseenter', () => {
          if (isPerfLow) return;
          isHovering = true;
        });

        stage.addEventListener('mousemove', (e) => {
          if (isPerfLow) return;
          isHovering = true;
          const rect = stage.getBoundingClientRect();
          const px = Math.max(0, Math.min(1, (e.clientX - rect.left) / Math.max(1, rect.width)));
          const py = Math.max(0, Math.min(1, (e.clientY - rect.top) / Math.max(1, rect.height)));
          mouseNX = (px - 0.5) * 2;
          mouseNY = (py - 0.5) * 2;
          if (glare) {
            glare.style.setProperty('--glare-x', (px * 100).toFixed(1) + '%');
            glare.style.setProperty('--glare-y', (py * 100).toFixed(1) + '%');
          }
        });

        /* 帧率守卫：每 2 秒统计一次。
           原实现有个严重缺陷：只要某一个 2 秒窗口平均帧耗时 >22ms，
           就永久切到 perf-low 且**不会恢复**——启动瞬间、切页、装补丁时的
           一次卡顿就足以把「自动旋转 + 鼠标跟随」永久关掉，表现出来就是
           「显卡模型不转了、也不跟随鼠标了，位置还偏了」（perf-low 会压平变换）。
           现在改成：连续 3 个窗口都差才降级；连续 3 个窗口都恢复到 45fps 以上
           且是自动降级（非用户手动选择）时自动恢复。 */
        stage.addEventListener('mouseleave', () => {
          isHovering = false;
          const ratio = Math.max(-1, Math.min(1, curRY / 24));
          orbitPhase = Math.asin(ratio);
        });

        let perfBad = 0;
        let perfGood = 0;
        let perfLowAuto = false;      // 只有「自动降级」才允许自动恢复
        let perfWarmup = true;        // 首个窗口不计：页面刚挂载时必然偏慢

        function tick3d(now) {
          if (motionPaused || isPageHidden || isWindowMinimized || state.currentPage !== 'device' || (isPerfLow && !perfLowAuto)) {
            lastTs = 0;
            return;
          }
          const rawDt = lastTs ? Math.min(80, now - lastTs) : 16;
          const dt = Math.min(.05, rawDt / 1000);
          lastTs = now;

          perfFrames++;
          perfAccumMs += rawDt;
          if (perfAccumMs > 2000) {
            const avgMs = perfAccumMs / Math.max(1, perfFrames);
            if (perfWarmup) {
              perfWarmup = false;
              perfBad = 0;
              perfGood = 0;
            } else if (avgMs > 22) {
              perfBad++;
              perfGood = 0;
              if (perfBad >= 3 && !isPerfLow) {
                isPerfLow = true;
                perfLowAuto = true;
                document.body.classList.add('perf-low');
                try { showToast('持续渲染压力较大，已临时切到低功耗动效', 'info'); } catch (e) {}
              }
            } else if (avgMs < 19) {
              perfGood++;
              perfBad = 0;
              if (perfGood >= 3 && isPerfLow && !perfLowManual) {
                isPerfLow = false;
                perfLowAuto = false;
                document.body.classList.remove('perf-low');
                try { showToast('性能已恢复，动效自动还原', 'info'); } catch (e) {}
              }
            } else {
              perfBad = 0;
              perfGood = 0;
            }
            perfAccumMs = 0;
            perfFrames = 0;
          }

          if (!isPageHidden && !isWindowMinimized && !isPerfLow && state.currentPage === 'device') {
            let targetRY, targetRX, targetRZ, targetScale, targetLiftY;

            if (isHovering) {
              targetRY = mouseNX * 30;
              targetRX = -mouseNY * 22 + 4;
              targetRZ = mouseNX * -2.0;
              targetScale = 1.08;
              targetLiftY = -4;
            } else {
              orbitPhase += dt * 1.05;
              targetRY = Math.sin(orbitPhase) * 24;
              targetRX = 7 + Math.cos(orbitPhase * 0.6) * 5.5;
              targetRZ = Math.sin(orbitPhase) * -1.4;
              targetScale = 1.02;
              targetLiftY = -1;
            }

            const damping = 1 - Math.exp(-dt * (isHovering ? 10 : 5));
            curRY += (targetRY - curRY) * damping;
            curRX += (targetRX - curRX) * damping;
            curRZ += (targetRZ - curRZ) * damping;
            curScale += (targetScale - curScale) * damping;
            curLiftY += (targetLiftY - curLiftY) * damping;

            card.style.transform =
              'translate3d(0, ' + curLiftY.toFixed(2) + 'px, 0) ' +
              'scale(' + curScale.toFixed(3) + ') ' +
              'rotateX(' + curRX.toFixed(2) + 'deg) ' +
              'rotateY(' + curRY.toFixed(2) + 'deg) ' +
              'rotateZ(' + curRZ.toFixed(2) + 'deg)';
          }
          schedule3d();
        }
        schedule3d();
      })();

      // Auto-Running Multi-Mode Power Reactor & Spectrum Waveform Engine (Sleep / Adaptive / Turbo)
      (function initCanvasEngines() {
        const ambientCanvas = document.getElementById('ambientParticleCanvas');
        const fireCanvas = document.getElementById('turboFireCanvas');
        const waveCanvas = document.getElementById('powerWaveCanvas');
        const powerStage = document.getElementById('powerAnimStage');
        if (!ambientCanvas || !fireCanvas || !waveCanvas) return;

        const aCtx = ambientCanvas.getContext('2d');
        const fCtx = fireCanvas.getContext('2d');
        const wCtx = waveCanvas.getContext('2d');

        let aw = (ambientCanvas.width = window.innerWidth);
        let ah = (ambientCanvas.height = window.innerHeight);

        const particles = Array.from({ length: 28 }, () => ({
          x: Math.random() * aw,
          y: Math.random() * ah,
          r: Math.random() * 1.5 + 0.6
        }));

        function drawStaticAmbient() {
          if (isPerfLow) return;
          const styles = getComputedStyle(document.body);
          const accentRgb = (styles.getPropertyValue('--accent-rgb') || '56, 189, 248').trim();
          aCtx.clearRect(0, 0, aw, ah);
          aCtx.fillStyle = 'rgba(' + accentRgb + ', 0.28)';
          for (let i = 0; i < particles.length; i++) {
            const p = particles[i];
            aCtx.beginPath();
            aCtx.arc(p.x, p.y, p.r, 0, Math.PI * 2);
            aCtx.fill();
          }
        }

        // Particle pools for the 3 distinct Power Presets on #turboFireCanvas
        const turboEmbers = Array.from({ length: 68 }, () => ({
          x: Math.random() * 860,
          y: Math.random() * 160,
          vx: (Math.random() - 0.35) * 2.8,
          vy: -(Math.random() * 2.6 + 1.2),
          size: Math.random() * 3.4 + 1.2,
          life: Math.random(),
          hue: Math.floor(Math.random() * 42) // 0=crimson, 20=orange, 40=gold
        }));

        const adaptiveNodes = Array.from({ length: 32 }, (_, i) => ({
          x: (i / 32) * 860,
          y: 25 + Math.random() * 110,
          vx: Math.random() * 1.6 + 0.8,
          r: Math.random() * 2.0 + 1.0
        }));

        const sleepMotes = Array.from({ length: 22 }, () => ({
          x: Math.random() * 860,
          y: Math.random() * 160,
          vy: -(Math.random() * 0.35 + 0.12),
          r: Math.random() * 2.2 + 0.8,
          phase: Math.random() * Math.PI * 2
        }));

        let wavePhase = 0;
        let shockwaveRadius = 12;
        let powerRaf = null;
        /* 换挡交叉淡化状态：捕获上一模式最后一帧，作为残影淡出 */
        let lastPresetDrawn = null;
        let presetTransition = { from: null, fromWave: null, start: 0 };
        const PRESET_FADE_MS = 520;
        /* 画布与卡片同尺寸（逃逸效果已回退，保留常量便于后续调整） */
        const FIRE_PAD = 0;
        let fireLogicalW = 0;
        let fireLogicalH = 0;

        function syncFireCanvasSize() {
          if (!powerStage) return;
          const rect = powerStage.getBoundingClientRect();
          /* fw/fh 仍是"卡片内容区"的逻辑尺寸，绘制坐标不用改；
             实际画布 buffer 四周各多 FIRE_PAD，画在外面的粒子不会被切掉。
             不用 max() 夹取，保证 buffer 与 CSS 尺寸 1:1，溢出部分才不失真 */
          const lw = Math.round(rect.width) || 780;
          const lh = Math.round(rect.height) || 156;
          fireLogicalW = lw;
          fireLogicalH = lh;
          const bw = lw + FIRE_PAD * 2;
          const bh = lh + FIRE_PAD * 2;
          if (fireCanvas.width !== bw) fireCanvas.width = bw;
          if (fireCanvas.height !== bh) fireCanvas.height = bh;
        }

        function drawPowerWaveFrame() {
          syncFireCanvasSize();
          const preset = (state.powerState && state.powerState.preset) || 'adaptive';
          const fw = fireCanvas.width;
          const fh = fireCanvas.height;
          const ww = waveCanvas.width;
          const wh = waveCanvas.height;

          /* 模式切换：先把上一模式的最后一帧抓下来，稍后叠在新画面上淡出 */
          if (lastPresetDrawn && lastPresetDrawn !== preset) {
            try {
              const offF = document.createElement('canvas');
              offF.width = fw;
              offF.height = fh;
              offF.getContext('2d').drawImage(fireCanvas, 0, 0);
              const offW = document.createElement('canvas');
              offW.width = ww;
              offW.height = wh;
              offW.getContext('2d').drawImage(waveCanvas, 0, 0);
              presetTransition.from = offF;
              presetTransition.fromWave = offW;
              presetTransition.start = performance.now();
            } catch (e) { /* 忽略过渡失败，保证动画继续 */ }
          }
          lastPresetDrawn = preset;

          /* 坐标系原点移到卡片左上角；-(FIRE_PAD) 之外的部分画在卡片外面 */
          fCtx.setTransform(1, 0, 0, 1, FIRE_PAD, FIRE_PAD);
          fCtx.clearRect(-FIRE_PAD, -FIRE_PAD, fw + FIRE_PAD * 2, fh + FIRE_PAD * 2);
          wCtx.clearRect(0, 0, ww, wh);

          const reactorCx = fw - 104;
          const reactorCy = fh * 0.5;

          // ===============================================================
          // MODE 1: TURBO ("满血狂暴") — Blazing Fire Embers, Shockwave Rings,
          // Plasma Lightning Arcs, 24-Bar Overdrive Spectrum & Triple Wave
          // ===============================================================
          if (preset === 'turbo') {
            wavePhase += 0.16;

            // 1A. Background radial heat aura around the reactor
            const aura = fCtx.createRadialGradient(reactorCx, reactorCy, 6, reactorCx, reactorCy, 190);
            aura.addColorStop(0, 'rgba(244, 63, 94, 0.42)');
            aura.addColorStop(0.45, 'rgba(249, 115, 22, 0.22)');
            aura.addColorStop(1, 'rgba(244, 63, 94, 0)');
            fCtx.fillStyle = aura;
            fCtx.fillRect(0, 0, fw, fh);

            // 1B. Expanding dual shockwave rings from reactor core
            shockwaveRadius = (shockwaveRadius + 2.4) % 150;
            for (let s = 0; s < 2; s++) {
              const r = (shockwaveRadius + s * 75) % 150;
              const alpha = Math.max(0, (1 - r / 150) * 0.55);
              fCtx.beginPath();
              fCtx.arc(reactorCx, reactorCy, 24 + r, 0, Math.PI * 2);
              fCtx.strokeStyle = s === 0 ? ('rgba(251, 191, 36, ' + alpha.toFixed(2) + ')') : ('rgba(244, 63, 94, ' + alpha.toFixed(2) + ')');
              fCtx.lineWidth = 2;
              fCtx.stroke();
            }

            // 1C. Crackling plasma lightning arcs around reactor core
            for (let a = 0; a < 4; a++) {
              const baseAngle = wavePhase * 0.9 + (a * Math.PI * 0.5);
              fCtx.beginPath();
              let lx = reactorCx + Math.cos(baseAngle) * 32;
              let ly = reactorCy + Math.sin(baseAngle) * 32;
              fCtx.moveTo(lx, ly);
              for (let seg = 1; seg <= 4; seg++) {
                const rad = 32 + seg * 11;
                const jitter = (Math.sin(wavePhase * 3.7 + a * 5 + seg * 2.3) * 0.24);
                lx = reactorCx + Math.cos(baseAngle + jitter) * rad;
                ly = reactorCy + Math.sin(baseAngle + jitter) * rad;
                fCtx.lineTo(lx, ly);
              }
              fCtx.strokeStyle = a % 2 === 0 ? 'rgba(253, 224, 71, 0.78)' : 'rgba(244, 63, 94, 0.82)';
              fCtx.lineWidth = 1.4;
              fCtx.stroke();
            }

            // 1D. 68 High-velocity rising flame & plasma embers across the stage
            for (let i = 0; i < turboEmbers.length; i++) {
              const e = turboEmbers[i];
              e.x += e.vx + Math.sin(wavePhase + i) * 0.65;
              e.y += e.vy;
              e.life -= 0.016;
              if (e.y < -8 || e.x < -10 || e.x > fw + 10 || e.life <= 0) {
                // Respawn near bottom or around reactor core
                if (i % 3 === 0) {
                  const ang = Math.random() * Math.PI * 2;
                  e.x = reactorCx + Math.cos(ang) * (22 + Math.random() * 35);
                  e.y = reactorCy + Math.sin(ang) * (22 + Math.random() * 35);
                  e.vx = Math.cos(ang) * (1.5 + Math.random() * 2.2);
                  e.vy = Math.sin(ang) * (1.5 + Math.random() * 2.2) - 0.8;
                } else {
                  e.x = Math.random() * fw;
                  e.y = fh + 4;
                  e.vx = (Math.random() - 0.3) * 2.4;
                  e.vy = -(Math.random() * 2.8 + 1.4);
                }
                e.life = 0.75 + Math.random() * 0.25;
              }

              // Ember trail
              fCtx.beginPath();
              fCtx.moveTo(e.x, e.y);
              fCtx.lineTo(e.x - e.vx * 2.6, e.y - e.vy * 2.6);
              fCtx.strokeStyle = 'rgba(249, 115, 22, ' + (e.life * 0.55).toFixed(2) + ')';
              fCtx.lineWidth = e.size * 0.7;
              fCtx.stroke();

              // Ember glowing head
              fCtx.beginPath();
              fCtx.arc(e.x, e.y, e.size, 0, Math.PI * 2);
              fCtx.fillStyle = e.hue > 26
                ? ('rgba(253, 224, 71, ' + (e.life * 0.92).toFixed(2) + ')')
                : (e.hue > 12
                  ? ('rgba(249, 115, 22, ' + (e.life * 0.88).toFixed(2) + ')')
                  : ('rgba(244, 63, 94, ' + (e.life * 0.88).toFixed(2) + ')'));
              fCtx.fill();
            }

            // 1E. Oscilloscope (#powerWaveCanvas): 24-Bar Full-Load Overdrive Spectrum + Triple Harmonic Wave
            const barCount = 24;
            const barGap = 3;
            const barW = (ww - (barCount - 1) * barGap) / barCount;
            const barGrad = wCtx.createLinearGradient(0, wh, 0, 4);
            barGrad.addColorStop(0, 'rgba(244, 63, 94, 0.35)');
            barGrad.addColorStop(0.55, 'rgba(249, 115, 22, 0.65)');
            barGrad.addColorStop(1, 'rgba(251, 191, 36, 0.92)');
            wCtx.fillStyle = barGrad;

            for (let b = 0; b < barCount; b++) {
              const surge = 0.72 + 0.26 * Math.abs(Math.sin(wavePhase * 1.3 + b * 0.45) * Math.cos(wavePhase * 0.8 - b * 0.25));
              const bh = Math.max(10, Math.min(wh - 6, surge * (wh - 8)));
              const bx = b * (barW + barGap);
              wCtx.fillRect(bx, wh - bh, barW, bh);
              // White-hot peak cap
              wCtx.fillStyle = 'rgba(254, 240, 138, 0.95)';
              wCtx.fillRect(bx, wh - bh - 2, barW, 2);
              wCtx.fillStyle = barGrad;
            }

            // High-frequency overdrive wave crest
            wCtx.beginPath();
            for (let x = 0; x <= ww; x += 3) {
              const y = wh * 0.38 +
                Math.sin(x * 0.045 + wavePhase * 2.2) * 11 +
                Math.cos(x * 0.09 - wavePhase * 3.1) * 5.5 +
                Math.sin(x * 0.18 + wavePhase * 4.5) * 2.5;
              if (x === 0) wCtx.moveTo(x, y);
              else wCtx.lineTo(x, y);
            }
            wCtx.strokeStyle = '#fef08a';
            wCtx.lineWidth = 2.2;
            wCtx.stroke();

          // ===============================================================
          // MODE 2: SLEEP ("极致静音") — Calm Emerald Cryo-Motes,
          // Low Eco Spectrum Bars & Smooth P8 Flatline Wave
          // ===============================================================
          } else if (preset === 'sleep') {
            wavePhase += 0.035;

            const cryoGlow = fCtx.createRadialGradient(reactorCx, reactorCy, 8, reactorCx, reactorCy, 150);
            cryoGlow.addColorStop(0, 'rgba(52, 211, 153, 0.22)');
            cryoGlow.addColorStop(1, 'rgba(52, 211, 153, 0)');
            fCtx.fillStyle = cryoGlow;
            fCtx.fillRect(0, 0, fw, fh);

            for (let i = 0; i < sleepMotes.length; i++) {
              const m = sleepMotes[i];
              m.y += m.vy;
              m.x += Math.sin(wavePhase + m.phase) * 0.25;
              if (m.y < -6) {
                m.y = fh + 6;
                m.x = Math.random() * fw;
              }
              fCtx.beginPath();
              fCtx.arc(m.x, m.y, m.r, 0, Math.PI * 2);
              fCtx.fillStyle = 'rgba(52, 211, 153, 0.42)';
              fCtx.fill();
            }

            // Low-power P8 eco bars (15% - 24% height)
            const barCount = 24;
            const barGap = 3;
            const barW = (ww - (barCount - 1) * barGap) / barCount;
            wCtx.fillStyle = 'rgba(52, 211, 153, 0.26)';
            for (let b = 0; b < barCount; b++) {
              const bh = 8 + Math.sin(wavePhase + b * 0.35) * 3.5;
              wCtx.fillRect(b * (barW + barGap), wh - bh, barW, bh);
            }

            // Smooth P8 baseline wave + area fill
            wCtx.beginPath();
            for (let x = 0; x <= ww; x += 4) {
              const y = wh * 0.68 + Math.sin(x * 0.02 + wavePhase) * 3.2;
              if (x === 0) wCtx.moveTo(x, y);
              else wCtx.lineTo(x, y);
            }
            wCtx.strokeStyle = '#34d399';
            wCtx.lineWidth = 2;
            wCtx.stroke();

          // ===============================================================
          // MODE 3: ADAPTIVE ("智能动态") — Cyber-Blue Data Stream Particles,
          // Dynamic Modulating Spectrum & Dual-Trace Harmonic Wave
          // ===============================================================
          } else {
            wavePhase += 0.065;

            const adaptGlow = fCtx.createRadialGradient(reactorCx, reactorCy, 8, reactorCx, reactorCy, 165);
            adaptGlow.addColorStop(0, 'rgba(56, 189, 248, 0.26)');
            adaptGlow.addColorStop(1, 'rgba(56, 189, 248, 0)');
            fCtx.fillStyle = adaptGlow;
            fCtx.fillRect(0, 0, fw, fh);

            for (let i = 0; i < adaptiveNodes.length; i++) {
              const n = adaptiveNodes[i];
              n.x += n.vx;
              if (n.x > fw + 12) {
                n.x = -12;
                n.y = 20 + Math.random() * (fh - 40);
              }
              fCtx.beginPath();
              fCtx.moveTo(n.x, n.y);
              fCtx.lineTo(n.x - n.vx * 8, n.y);
              fCtx.strokeStyle = 'rgba(56, 189, 248, 0.35)';
              fCtx.lineWidth = 1.2;
              fCtx.stroke();

              fCtx.beginPath();
              fCtx.arc(n.x, n.y, n.r, 0, Math.PI * 2);
              fCtx.fillStyle = 'rgba(56, 189, 248, 0.72)';
              fCtx.fill();
            }

            // Responsive adaptive spectrum bars
            const barCount = 24;
            const barGap = 3;
            const barW = (ww - (barCount - 1) * barGap) / barCount;
            wCtx.fillStyle = 'rgba(56, 189, 248, 0.32)';
            for (let b = 0; b < barCount; b++) {
              const ratio = 0.28 + 0.38 * Math.pow(Math.sin(wavePhase * 0.75 + b * 0.28) * 0.5 + 0.5, 1.6);
              const bh = Math.max(8, ratio * (wh - 10));
              wCtx.fillRect(b * (barW + barGap), wh - bh, barW, bh);
            }

            // Secondary harmonic trace (Indigo)
            wCtx.beginPath();
            for (let x = 0; x <= ww; x += 4) {
              const y = wh * 0.54 + Math.cos(x * 0.024 - wavePhase * 0.9) * 7.5;
              if (x === 0) wCtx.moveTo(x, y);
              else wCtx.lineTo(x, y);
            }
            wCtx.strokeStyle = 'rgba(129, 140, 248, 0.68)';
            wCtx.lineWidth = 1.5;
            wCtx.stroke();

            // Primary harmonic trace (Cyan)
            wCtx.beginPath();
            for (let x = 0; x <= ww; x += 4) {
              const y = wh * 0.50 + Math.sin(x * 0.028 + wavePhase * 1.2) * 8.5 + Math.cos(x * 0.055 - wavePhase) * 3.2;
              if (x === 0) wCtx.moveTo(x, y);
              else wCtx.lineTo(x, y);
            }
            wCtx.strokeStyle = '#38bdf8';
            wCtx.lineWidth = 2;
            wCtx.stroke();
          }

          /* 换挡残影淡出：旧模式的画面透明度线性衰减，与新画面自然融合 */
          if (presetTransition.from && presetTransition.start) {
            const k = (performance.now() - presetTransition.start) / PRESET_FADE_MS;
            if (k >= 1) {
              presetTransition.from = null;
              presetTransition.fromWave = null;
              presetTransition.start = 0;
            } else {
              const a = 1 - k;
              fCtx.save();
              fCtx.setTransform(1, 0, 0, 1, 0, 0);
              fCtx.globalAlpha = a * a;
              fCtx.drawImage(presetTransition.from, 0, 0);
              fCtx.restore();
              if (presetTransition.fromWave) {
                wCtx.save();
                wCtx.globalAlpha = a * a;
                wCtx.drawImage(presetTransition.fromWave, 0, 0);
                wCtx.restore();
              }
            }
          }

          if (!motionPaused && !isPerfLow && !isPageHidden && !isWindowMinimized && state.currentPage === 'power') {
            powerRaf = requestAnimationFrame(drawPowerWaveFrame);
          } else {
            powerRaf = null;
          }
        }

        window.__ensurePowerAnimLoop = function() {
          if (!motionPaused && state.currentPage === "power" && !powerRaf && !isPerfLow && !isPageHidden && !isWindowMinimized) {
            powerRaf = requestAnimationFrame(drawPowerWaveFrame);
          }
        };

        let resizeTimer;
        window.addEventListener('resize', () => {
          clearTimeout(resizeTimer);
          resizeTimer = setTimeout(() => {
            aw = ambientCanvas.width = window.innerWidth;
            ah = ambientCanvas.height = window.innerHeight;
            drawStaticAmbient();
            syncFireCanvasSize();
          }, 120);
        });

        drawStaticAmbient();
        setTimeout(() => {
          drawPowerWaveFrame();
        }, 120);
      })();

      /* =======================================================================
         BOOT & HOST INITIALIZATION
         ======================================================================= */
      if (hasHost) {
        window.chrome.webview.addEventListener('message', (e) => {
          handleIncomingEnvelope(e.data);
        });
      }

      renderDevicePage();
      renderUnlockPage();
      renderSpoofPage();
      renderPowerPage();
      renderDlssPage();
      renderOverlayPage();
      renderDualPage();
      renderMaintenancePage();
      renderLogsPage();
      renderUpdatePage();

      if (hasHost) {
        sendCmd('app.init', {}).then(r => {
          if (r.ok && state.deviceSnapshot) requestAnimationFrame(() => requestAnimationFrame(() =>
            sendCmd('app.ready', { ms: Math.round(performance.now() - bootTimestamp) })));
        });
      }
      setTimeout(() => { if (!receivedAnyEvt) document.getElementById('hostNotice').hidden = false; }, hasHost ? 5000 : 0);

      /* =======================================================================
         自绘提示框
         原生 title 属性会弹出系统那个灰黄方框，和界面完全不搭。
         这里把 title 统一转成 data-tip，用自绘浮层显示；新插入的节点在首次
         悬停时也会被自动转换，所以模板里不用改任何标记。
         ======================================================================= */
      (function initHxTooltip() {
        let tipEl = null;

        // 窗口按钮和仓库地址允许纯英文悬浮提示。
        const TIP_ALLOWED = '.window-dots, #aboutRepos .about-repo';

        function allowed(el) {
          return !!(el && el.closest && el.closest(TIP_ALLOWED));
        }

        function convert(el) {
          if (!el || !el.getAttribute) return null;
          const t = el.getAttribute('title');
          if (allowed(el)) {
            if (t) {
              el.setAttribute('data-tip', t);
              el.removeAttribute('title');
            }
            return el.getAttribute('data-tip');
          }
          /* 非白名单：只抹掉「不含中文」的 title（TU102、PCIe x16 这类技术代号，
             没必要弹系统灰黄框）。含中文的是写给用户看的解释文案，必须保留；
             保留时统一转成 data-tip 交给自绘浮层显示，原生 tooltip 依旧不会出现。 */
          if (t) {
            if (/[\u4e00-\u9fa5]/.test(t)) {
              el.setAttribute('data-tip', t);
              el.removeAttribute('title');
              return el.getAttribute('data-tip');
            }
            el.removeAttribute('title');
          }
          if (el.hasAttribute('data-tip')) el.removeAttribute('data-tip');
          return null;
        }

        document.querySelectorAll('[title]').forEach(convert);

        // 渲染函数会通过 innerHTML 插入带 title 的节点，这里持续兜住，
        // 保证原生系统小方框一次都不会弹出来
        try {
          const sweep = function () {
            const list = document.querySelectorAll('[title]');
            for (let i = 0; i < list.length; i++) convert(list[i]);
          };
          new MutationObserver(sweep).observe(document.body, { childList: true, subtree: true });
          setTimeout(sweep, 800);
          setTimeout(sweep, 2500);
        } catch (e) { }

        function ensureTip() {
          if (tipEl) return tipEl;
          tipEl = document.createElement('div');
          tipEl.className = 'hx-tip';
          tipEl.setAttribute('role', 'tooltip');
          document.body.appendChild(tipEl);
          return tipEl;
        }

        function place(x, y) {
          const r = tipEl.getBoundingClientRect();
          let left = x + 14;
          let top = y + 18;
          if (left + r.width > window.innerWidth - 8) left = window.innerWidth - r.width - 8;
          if (top + r.height > window.innerHeight - 8) top = y - r.height - 14;
          tipEl.style.left = Math.max(8, left) + 'px';
          tipEl.style.top = Math.max(8, top) + 'px';
        }

        function hideTip() {
          if (tipEl) tipEl.classList.remove('show');
        }

        document.addEventListener('mouseover', function (e) {
          const el = e.target && e.target.closest ? e.target.closest('[data-tip],[title]') : null;
          if (!el) { hideTip(); return; }
          const text = convert(el);
          if (!text) { hideTip(); return; }
          const box = ensureTip();
          if (box.textContent !== text) box.textContent = text;
          box.classList.add('show');
          place(e.clientX, e.clientY);
        });

        document.addEventListener('mousemove', function (e) {
          if (tipEl && tipEl.classList.contains('show')) place(e.clientX, e.clientY);
        });

        document.addEventListener('mouseout', function (e) {
          const el = e.target && e.target.closest ? e.target.closest('[data-tip]') : null;
          if (el) hideTip();
        });

        window.addEventListener('blur', hideTip);
        document.addEventListener('click', hideTip);
      })();

    })();
  
