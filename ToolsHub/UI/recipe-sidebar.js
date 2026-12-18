/* ToolsHub / UI / recipe-sidebar.js
 *
 * 配方页面脚本，由“小工具集合”独立窗口整页挂载（standalone 模式）；
 * 保留侧栏挂载能力用于兼容旧入口。把已经跑稳的脚本固化成"选对象 → 点执行"的离线工具，
 * 不经过模型、不花 token。
 *
 * ── 与宿主的约定 ──
 *   web → host : window.chrome.webview.postMessage(JSON字符串)
 *   host → web : 调用 window.txRecipes.onHostMessage(对象)
 *
 * 所有消息都带 type 字段。请求带 seq，响应原样带回，
 * 这样迟到的响应不会盖掉新的界面状态 —— 点两次"取选择"时尤其重要。
 *
 * ── 这里刻意不做的事 ──
 *   1. 不在前端缓存对象 Id 去做"智能恢复"。绑定过期就显示过期，让用户重选。
 *      拿一个可能已经指向别的对象的 Id 去执行，是这个功能最坏的失败方式。
 *   2. 不在前端判断参数够不够就直接跑。够不够由宿主再校验一次 ——
 *      前端只负责把按钮置灰，不负责保证。
 */
(function () {
    'use strict';

    var seq = 0;
    var pending = {};          // seq -> 回调
    var _pickTimers = {};      // "recipeId:param" -> 取选择超时定时器
    var _runTimers = {};       // recipeId -> 执行超时定时器
    var state = {
        activeTab: 'recipes',   // 默认展示已固化配方，候选片段独立显示
        recipes: [],           // 配方列表
        candidates: [],        // 可固化为配方的片段
        study: null,           // 当前 study 名，换 study 时绑定全部作废
        bindings: {},          // recipeId -> { paramName: {id,name,type,study} }
        open: {},              // recipeId -> 是否展开
        running: {},           // recipeId -> 是否执行中
        queries: {},          // recipeId:param -> session-only type/name conditions
        picking: {},           // "recipeId:param" -> 是否正在取选择
        pickError: {}          // "recipeId:param" -> 最近一次取选择的错误文本
    };

    var root, bodyEl, noticeEl;
    var tabButtons = {};

    function notice(ok, text) {
        if (!noticeEl) return;
        noticeEl.className = 'rcp-notice rcp-msg ' + (ok ? 'rcp-msg-ok' : 'rcp-msg-bad');
        noticeEl.textContent = text || '';
        noticeEl.hidden = !text;
    }

    function reveal(payload) {
        send('recipe.reveal', payload, function (r) {
            if (!r || r.ok === false) { notice(false, (r && r.error) || '查看详情失败。'); return; }
            // 独立页面宿主直接回传文档内容，在本页弹层查看，不依赖聊天窗口。
            if (r.document != null && typeof window.txShowDocument === 'function') {
                window.txShowDocument(r.title || '配方文档', r.document);
            }
        });
    }

    // ── 与宿主通信 ──

    function send(type, payload, cb) {
        var msg = payload || {};
        msg.type = type;
        msg.seq = ++seq;
        if (cb) pending[msg.seq] = cb;
        try {
            window.chrome.webview.postMessage(JSON.stringify(msg));
        } catch (e) {
            // 宿主不在（比如浏览器里单独打开调试）时不要静默 ——
            // 界面会一直转圈，看不出是通信断了还是宿主卡住。
            delete pending[msg.seq];
            if (cb) cb({ ok: false, error: '未连接到 Process Simulate 宿主。' });
        }
    }

    function onHostMessage(msg) {
        if (!msg) return;
        if (msg.type === 'recipe.sidebar.layout') {
            // 最大化或屏幕空间不足时使用覆盖式侧栏，保持聊天区原有布局宽度。
            if (root) root.classList.toggle('rcp-overlay', !!msg.overlay);
            return;
        }
        if (msg.seq && pending[msg.seq]) {
            var cb = pending[msg.seq];
            delete pending[msg.seq];
            cb(msg);
            return;
        }
        // 迟到的执行结果:超时兜底已把界面解锁,但宿主可能还在跑、结果刚到。
        // 靠 type 兜底投递,把真实结果补写到卡片上 —— 不能让"执行超时"冤枉宿主。
        if (msg.type === 'recipe.run.result' && msg.recipeId) {
            var rid = msg.recipeId;
            state.running[rid] = false;
            flash(rid, !!msg.ok, msg.text || msg.error || (msg.ok ? '执行完成。' : '执行失败。'));
            state.open[rid] = true;
            render();
            send('recipe.list', {}, function (r2) {
                if (r2 && r2.ok !== false) {
                    state.recipes = r2.recipes || state.recipes;
                    state.candidates = r2.candidates || state.candidates;
                    state.hostBusy = !!r2.busy;
                    render();
                }
            });
            return;
        }
        // 无 seq 的是宿主主动推送
        if (msg.type === 'recipe.changed') refresh();
        else if (msg.type === 'recipe.studyChanged') {
            // 换 study：所有绑定作废。不尝试按名字重新解析 ——
            // 同名对象在一个 study 里都可能有多个，跨 study 猜就是纯赌。
            state.study = msg.study || null;
            state.bindings = {};
            state.lastResult = {};
            render();
            refresh();
        }
    }

    // ── 数据 ──

    function refresh() {
        send('recipe.list', {}, function (r) {
            if (!r || r.ok === false) { renderError(r && r.error); return; }
            if (state.study !== (r.study || null)) {
                state.bindings = {};
                state.lastResult = {};
            }
            state.recipes = r.recipes || [];
            state.candidates = r.candidates || [];
            state.study = r.study || null;
            state.hostBusy = !!r.busy;
            state.savedArgs = r.savedArgs || {};
            state.schemas = state.schemas || {};
            state.recipes.forEach(function (rec) {
                var schema = JSON.stringify([(rec.params || []).map(function(p){ var copy = Object.assign({}, p); delete copy.objectTypes; delete copy.objectTypesLoaded; delete copy.typesLoading; return copy; }), rec.actions || []]);
                if (state.schemas[rec.id] && state.schemas[rec.id] !== schema) {
                    delete state.bindings[rec.id];
                    if (state.lastResult) delete state.lastResult[rec.id];
                }
                state.schemas[rec.id] = schema;
            });
            render();
        });
    }

    function bindingOf(recipeId, paramName) {
        var b = state.bindings[recipeId];
        if (!b) return null;
        var v = b[paramName];
        if (!v) return null;
        // study 对不上就当没绑
        if (state.study && v.study && v.study !== state.study) {
            return { stale: true, name: v.name };
        }
        return v;
    }

    function setBinding(recipeId, paramName, val) {
        if (!state.bindings[recipeId]) state.bindings[recipeId] = {};
        if (val === null) delete state.bindings[recipeId][paramName];
        else {
            val.study = state.study;
            state.bindings[recipeId][paramName] = val;
        }
    }

    function scalarValue(rec, p, action) {
        if (action && Object.prototype.hasOwnProperty.call(action.args || {}, p.name)) return action.args[p.name];
        var b = bindingOf(rec.id, p.name);
        if (b && b.value !== undefined) return b.value;
        var saved = (state.savedArgs || {})[rec.id] || {};
        if (saved[p.name] !== undefined) return saved[p.name];
        return p.def != null ? p.def : (p.kind === 'bool' ? false : '');
    }

    function fixedByActions(rec, p) {
        return (rec.actions || []).length > 0 && rec.actions.every(function (a) {
            return Object.prototype.hasOwnProperty.call(a.args || {}, p.name);
        });
    }

    function parameterIssue(rec, action) {
        for (const p of rec.params || []) {
            const label = '“' + (p.label || p.name) + '”';
            if (p.kind === 'object' || p.kind === 'objects') {
                const bound = bindingOf(rec.id, p.name);
                if (p.required && (!bound || bound.stale)) return '请在当前研究中选择' + label + '。';
                continue;
            }
            const v = scalarValue(rec, p, action);
            if (v == null || String(v).trim() === '') {
                if (p.required) return '请填写' + label + '。';
                continue;
            }
            if (p.kind === 'number' && !Number.isFinite(Number(v))) return label + '需要有效数字。';
            if (p.kind === 'color' && !/^#[0-9a-f]{6}$/i.test(String(v))) return label + '需要 #RRGGBB 格式的颜色。';
            if ((p.choices || []).length && !p.choices.some(c => c.value === String(v))) return '请重新选择' + label + '。';
        }
        return '';
    }

    function isObjectKind(kind) { return kind === 'object' || kind === 'objects'; }

    var tagLabels = {
        robot: '机器人', label: '标注', location: '位置', transform: '变换', coordinate: '坐标',
        weld: '焊点', operation: '操作', query: '查询', selection: '选中对象', physical: '物理对象',
        mfg: '制造对象', scene: '场景', kinematics: '运动学', tcp: 'TCP', collision: '碰撞',
        export: '导出', simulation: '仿真', leadingpart: '主零件', traverse: '遍历', find: '查找',
        create: '创建', logging: '日志', rename: '重命名', align: '对齐', alignment: '对齐',
        device: '设备', batch: '批量处理', delete: '删除', inspect: '检查', scan: '扫描',
        dict: '数据映射', dedup: '去重'
    };

    // 任一配方在执行中(执行/取选择期间冻结其它按钮,避免并行占用 PS)
    function anyRecipeRunning() {
        if (state.hostBusy) return true;
        for (var k in state.running) if (state.running[k]) return true;
        return false;
    }

    // ── 渲染 ──

    function el(tag, cls, text) {
        var e = document.createElement(tag);
        if (cls) e.className = cls;
        if (text !== undefined && text !== null) e.textContent = text;
        return e;
    }

    var icons = {
        upload: 'M12 16V3m-5 5 5-5 5 5M4 15v6h16v-6',
        download: 'M12 3v12m-5-5 5 5 5-5M4 15v6h16v-6',
        refresh: 'M20 10a8 8 0 1 0-1 7M20 4v6h-6',
        reset: 'M4 10a8 8 0 1 1 1 7M4 4v6h6',
        target: 'M20 12a8 8 0 1 1-16 0 8 8 0 1 1 16 0M12 2v5m0 10v5M2 12h5m10 0h5M13 12a1 1 0 1 1-2 0 1 1 0 1 1 2 0',
        search: 'M17 10a7 7 0 1 1-14 0 7 7 0 1 1 14 0m-2 5 6 6',
        close: 'M6 6l12 12M18 6 6 18',
        trash: 'M3 6h18M9 6V3h6v3M5 6l1 15h12l1-15M10 10v7m4-7v7',
        file: 'M14 3H5v18h14V8zM14 3v5h5M9 12h6M9 16h6',
        code: 'M7 7l-5 5 5 5M17 7l5 5-5 5M14 4l-4 16',
        preview: 'M2 12Q12-4 22 12 12 28 2 12ZM15 12a3 3 0 1 1-6 0 3 3 0 1 1 6 0',
        copy: 'M9 9h12v12H9zM15 6V3H3v12h3',
        check: 'M4 12l5 5L20 6'
    };

    function setIcon(button, icon, label) {
        button.title = label;
        button.setAttribute('aria-label', label);
        button.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="' + icons[icon] + '"/></svg>';
    }

    function iconButton(icon, label, cls) {
        var button = el('button', 'rcp-iconbtn' + (cls ? ' ' + cls : ''));
        button.type = 'button';
        setIcon(button, icon, label);
        return button;
    }

    function renderResult(id, result) {
        var box = el('div', 'rcp-msg rcp-result ' + (result.ok ? 'rcp-msg-ok' : 'rcp-msg-bad'));
        var tools = el('div', 'rcp-result-tools');
        var toggle = iconButton('code', '查看原文');
        var copy = iconButton('copy', '复制原文');
        var clear = iconButton('close', '清除结果');
        var output = el('div', 'rcp-output');
        tools.append(el('strong', null, result.ok ? '执行完成' : '执行未完成'), toggle, copy, clear);
        box.append(tools, output);
        function show() {
            setIcon(toggle, result.raw ? 'preview' : 'code', result.raw ? '预览结果' : '查看原文');
            output.replaceChildren(result.raw ? el('pre', 'rcp-raw', result.text) : renderDescription('rcp-preview', result.text));
        }
        toggle.onclick = function () { result.raw = !result.raw; show(); };
        copy.onclick = async function () {
            copy.disabled = true;
            var ok = await window.copyText(result.text);
            setIcon(copy, ok ? 'check' : 'close', ok ? '已复制' : '复制失败');
            if (!ok) notice(false, '复制失败，请手动选择原文复制。');
            setTimeout(function () { setIcon(copy, 'copy', '复制原文'); copy.disabled = false; }, 1400);
        };
        clear.onclick = function () { delete state.lastResult[id]; render(); };
        show();
        return box;
    }

    function renderDescription(cls, text) {
        // 复用聊天的 Markdown 渲染器（先转义 HTML），统一标题、列表和代码块格式。
        var description = el('div', cls + ' rcp-markdown msg-content');
        if (typeof window.renderMarkdown === 'function') {
            description.innerHTML = window.renderMarkdown(text);
        } else {
            description.textContent = text;
            description.className += ' rcp-markdown-fallback';
        }
        return description;
    }

    function selectTab(tab, focus) {
        state.activeTab = tab;
        render();
        if (focus && tabButtons[tab]) tabButtons[tab].focus();
    }

    function updateTabs() {
        ['recipes', 'candidates'].forEach(function (tab) {
            var button = tabButtons[tab];
            if (!button) return;
            var selected = state.activeTab === tab;
            var count = tab === 'recipes' ? state.recipes.length : state.candidates.length;
            button.textContent = (tab === 'recipes' ? '我的配方' : '待固化') + '（' + count + '）';
            button.className = 'rcp-tab rcp-tab-' + tab + (selected ? ' rcp-tab-active' : '');
            button.setAttribute('aria-selected', selected ? 'true' : 'false');
            button.tabIndex = selected ? 0 : -1;
        });
        if (bodyEl) bodyEl.setAttribute('aria-labelledby', 'rcp-tab-' + state.activeTab);
    }

    function candidateTitle(c) {
        // 使用已有说明作能力名称，不根据代码猜功能；原始片段名保留在副标题中。
        var lines = (c.description || '').split(/\r?\n/);
        var inFence = false;
        for (var i = 0; i < lines.length; i++) {
            var line = lines[i].trim();
            if (/^(`{3,}|~{3,})/.test(line)) { inFence = !inFence; continue; }
            if (inFence) continue;
            line = line.replace(/^\s*(?:#{1,6}|[-*+]|\d+[.)])\s+/, '')
                .replace(/\[([^\]]+)\]\([^)]+\)/g, '$1')
                .replace(/[*`]/g, '').trim();
            if (!line || /^(?:用途|功能|功能说明|说明|使用方法|代码)[：:]?$/.test(line)
                || /^未记录用途说明/.test(line) || /^</.test(line)) continue;
            var content = line.replace(/^\[[^\]]*\]\s*/, '');
            if (/^(?:var|using|return|if|for|foreach|while|class|public|private|static|const|int|double|bool|string|object|import|from)\b/.test(content)
                || /^[\w.]+\s*(?:=|\()/.test(content)) continue;
            var title = content.split('。')[0];
            return title.length > 48 ? title.substring(0, 48) + '…' : title;
        }
        if (c.name && !/^auto[_-]/i.test(c.name) && /[\u4e00-\u9fff]/.test(c.name)) return c.name;
        if (c.tags && c.tags.length)
            return '相关能力：' + c.tags.slice(0, 3).map(function (tag) { return tagLabels[tag] || tag; }).join('、');
        return '待整理的代码片段';
    }

    function render() {
        if (!bodyEl) return;
        updateTabs();
        bodyEl.innerHTML = '';

        if (state.activeTab === 'recipes') {
            if (state.recipes.length) {
                state.recipes.forEach(function (rec) { bodyEl.appendChild(renderCard(rec)); });
                return;
            }
            var em = el('div', 'rcp-empty');
            em.appendChild(el('div', null, '还没有已固化配方。'));
            em.appendChild(el('div', null,
                '可导入分享的配方，或将已成功运行的片段整理为配方。'));
            if (state.candidates.length) {
                var view = el('button', 'rcp-btn rcp-empty-action', '查看待固化（' + state.candidates.length + '）');
                view.onclick = function () { selectTab('candidates', true); };
                em.appendChild(view);
            }
            bodyEl.appendChild(em);
            return;
        }

        bodyEl.appendChild(el('div', 'rcp-candidate-note',
            '这些片段已成功运行，整理用途和参数后才能作为配方使用。'));
        if (!state.candidates.length) {
            bodyEl.appendChild(el('div', 'rcp-empty', '暂无待固化片段。已整理的配方可在“我的配方”中使用。'));
        } else {
            state.candidates.forEach(function (c) { bodyEl.appendChild(renderCandidate(c)); });
        }
    }

    function renderError(text) {
        if (!bodyEl) return;
        bodyEl.innerHTML = '';
        var em = el('div', 'rcp-empty', text || '加载配方失败。');
        bodyEl.appendChild(em);
    }

    function renderCard(rec) {
        var card = el('div', 'rcp-card' + (state.open[rec.id] ? ' rcp-open' : ''));

        // 头
        var head = el('div', 'rcp-card-head');
        head.appendChild(el('span', 'rcp-caret', state.open[rec.id] ? '▼' : '▶'));
        head.appendChild(el('span', 'rcp-name', rec.name));
        head.onclick = function () {
            state.open[rec.id] = !state.open[rec.id];
            render();
        };
        card.appendChild(head);

        var meta = el('div', 'rcp-card-meta');
        meta.appendChild(el('span', 'rcp-status rcp-status-ready', '已固化'));
        meta.appendChild(el('span', 'rcp-lang', rec.lang === 'python' ? 'PY' : 'C#'));
        var deleteBtn = iconButton('trash', '删除此配方', 'rcp-delete');
        deleteBtn.disabled = anyRecipeRunning();
        var deleteConfirm = el('div', 'rcp-delete-confirm');
        deleteConfirm.hidden = true;
        deleteConfirm.setAttribute('role', 'group');
        deleteConfirm.setAttribute('aria-label', '删除配方确认');
        deleteConfirm.appendChild(el('p', 'rcp-delete-question', '确定删除“' + rec.name + '”吗？'));
        var confirmActions = el('div', 'rcp-confirm-actions');
        var cancelDelete = el('button', 'rcp-btn', '取消');
        var confirmDelete = el('button', 'rcp-btn rcp-danger', '确认删除');
        function closeDeleteConfirm() { deleteConfirm.hidden = true; deleteBtn.focus(); }
        cancelDelete.onclick = closeDeleteConfirm;
        deleteConfirm.onkeydown = function (event) {
            if (event.key === 'Escape' && !cancelDelete.disabled) { event.preventDefault(); closeDeleteConfirm(); }
        };
        deleteBtn.onclick = function () {
            if (anyRecipeRunning() || deleteBtn.disabled) return;
            deleteConfirm.hidden = false;
            cancelDelete.focus();
        };
        confirmDelete.onclick = function () {
            if (deleteConfirm.hidden || anyRecipeRunning() || confirmDelete.disabled) return;
            deleteBtn.disabled = confirmDelete.disabled = cancelDelete.disabled = true;
            send('recipe.delete', { recipeId: rec.id }, function (r) {
                deleteBtn.disabled = confirmDelete.disabled = anyRecipeRunning();
                cancelDelete.disabled = false;
                notice(!!(r && r.ok), (r && (r.text || r.error)) || '删除失败。');
                if (!r || !r.ok) return;
                delete state.bindings[rec.id];
                delete state.open[rec.id];
                delete state.schemas[rec.id];
                if (state.lastResult) delete state.lastResult[rec.id];
                refresh();
            });
        };
        confirmActions.appendChild(cancelDelete);
        confirmActions.appendChild(confirmDelete);
        deleteConfirm.appendChild(confirmActions);
        var metaTools = el('div', 'rcp-meta-actions');
        meta.appendChild(metaTools);
        card.appendChild(meta);
        card.appendChild(deleteConfirm);
        // 体
        var body = el('div', 'rcp-card-body');
        if (rec.description) {
            var guide = el("details", "rcp-guide");
            state.guideOpen = state.guideOpen || {};
            guide.open = !!state.guideOpen[rec.id];
            guide.appendChild(el("summary", null, "使用说明"));
            guide.appendChild(renderDescription("rcp-desc", rec.description));
            guide.ontoggle = function () { state.guideOpen[rec.id] = guide.open; };
            body.appendChild(guide);
        }

        (rec.params || []).forEach(function (p) {
            if (!fixedByActions(rec, p)) body.appendChild(renderParam(rec, p, function () { card.updateRunButtons(); }));
        });

        var reset = iconButton('reset', '恢复默认值', 'rcp-reset');
        reset.disabled = anyRecipeRunning();
        reset.onclick = function () {
            (rec.params || []).forEach(function (p) {
                if (!isObjectKind(p.kind)) setBinding(rec.id, p.name, { value: p.def != null ? p.def : (p.kind === 'bool' ? false : '') });
            });
            render();
        };
        if ((rec.params || []).some(function (p) { return !isObjectKind(p.kind) && !fixedByActions(rec, p); })) metaTools.appendChild(reset);

        // 底部动作
        var act = el('div', 'rcp-actions');
        var running = !!state.running[rec.id];
        var runButtons = [];
        ((rec.actions || []).length ? rec.actions : [null]).forEach(function (action) {
            var runBtn = el('button', 'rcp-run' + (running ? ' rcp-running' : ''), running ? '执行中…' : (action ? action.label : '执行'));
            runBtn.onclick = function () { run(rec, action); };
            runButtons.push({ button: runBtn, action: action });
            act.appendChild(runBtn);
        });
        var hint = el('div', 'rcp-stat');
        hint.setAttribute('aria-live', 'polite');
        body.appendChild(hint);
        card.updateRunButtons = function () {
            var busy = anyRecipeRunning();
            runButtons.forEach(function (item) {
                var issue = busy ? '已有配方在执行中，请等待完成。' : parameterIssue(rec, item.action);
                item.button.disabled = !!issue;
                item.button.title = issue || '执行';
            });
            hint.textContent = !busy && runButtons.every(x => x.button.disabled) ? runButtons[0].button.title : '';
        };
        card.updateRunButtons();

        var stat = el('span', 'rcp-stat');
        if ((rec.runCount || 0) + (rec.failCount || 0) > 0) {
            var ok = el('span', 'rcp-ok', String(rec.runCount || 0));
            var bad = el('span', 'rcp-bad', String(rec.failCount || 0));
            stat.appendChild(ok);
            stat.title = '执行成功 / 失败次数';
            stat.appendChild(document.createTextNode(' / '));
            stat.appendChild(bad);
        }
        act.appendChild(stat);

        var codeBtn = iconButton('file', '查看配方内容');
        codeBtn.title = '查看配方文档';
        codeBtn.onclick = function () { reveal({ recipeId: rec.id }); };
        metaTools.appendChild(codeBtn);

        var exportBtn = iconButton('download', '导出配方', 'rcp-export');
        exportBtn.title = '导出 Markdown 文件，分享给其他人导入使用';
        exportBtn.onclick = function () {
            exportBtn.disabled = true;
            send('recipe.export', { recipeId: rec.id }, function (r) {
                exportBtn.disabled = false;
                if (r && r.cancelled) return;
                notice(!!(r && r.ok), (r && (r.text || r.error)) || '导出失败。');
            });
        };
        metaTools.appendChild(exportBtn);
        metaTools.appendChild(deleteBtn);

        body.appendChild(act);

        // 上次执行结果
        var last = state.lastResult && state.lastResult[rec.id];
        if (last) body.appendChild(renderResult(rec.id, last));

        card.appendChild(body);
        return card;
    }

    function loadObjectTypes(rec, p) {
        if (p.typesLoading || anyRecipeRunning()) return;
        p.typesLoading = true;
        var study = state.study, finished = false;
        var timer = setTimeout(function () { if (finished) return; finished = true; p.typesLoading = false; p.objectTypesLoaded = true; notice(false, '读取类型超时，可点击刷新类型重试。'); render(); }, 5000);
        send('recipe.objectTypes', {recipeId:rec.id, param:p.name, study:study}, function (msg) {
            if (finished) return; finished = true; clearTimeout(timer); p.typesLoading = false;
            if (study !== state.study || !state.recipes.some(function(r){ return r === rec; })) return;
            p.objectTypesLoaded = true;
            if (!msg || !msg.ok) { notice(false, msg && msg.error || '读取场景类型失败。'); render(); return; }
            p.objectTypes = msg.objectTypes || [{label:'全部类型',value:'all'}];
            var query = objectQuery(rec,p);
            if (!p.objectTypes.some(function(c){ return c.value === query.type; })) { query.type = 'all'; setBinding(rec.id,p.name,null); }
            render();
        });
    }

    function objectQuery(rec, p) {
        var key = rec.id + ':' + p.name;
        return state.queries[key] || (state.queries[key] = { type: 'all', name: '' });
    }

    function renderParam(rec, p, updateButtons) {
        var wrap = el('div', 'rcp-param');

        var lab = el('label', 'rcp-param-label');
        lab.appendChild(document.createTextNode(p.label || p.name));
        if (p.required) lab.appendChild(el('span', 'rcp-req', '*'));
        lab.title = p.help || '';
        wrap.appendChild(lab);

        if (isObjectKind(p.kind)) {
            var row = el('div', 'rcp-pick');
            var b = bindingOf(rec.id, p.name);
            var key = rec.id + ':' + p.name;
            var picking = !!state.picking[key];
            var pickErr = state.pickError[key];
            var busy = anyRecipeRunning();

            var slotCls = 'rcp-slot';
            var slotText;
            if (picking) { slotCls += ' rcp-picking'; slotText = '取选择中…'; }
            else if (pickErr) { slotCls += ' rcp-pick-err'; slotText = pickErr; }
            else if (!b) { slotCls += ' rcp-unset'; slotText = '未选取'; }
            else if (b.stale) { slotCls += ' rcp-stale'; slotText = '绑定已失效（' + (b.name || '') + '）请重选'; }
            else slotText = b.name + (b.count > 1 ? '  等 ' + b.count + " 项" : '');

            var slot = el('div', slotCls, slotText);
            if (b && !b.stale && b.id) slot.title = 'Id: ' + b.id;
            else if (pickErr) slot.title = pickErr;
            row.appendChild(slot);

            var pick = iconButton('target', picking ? '取选中…' : '获取 PS 当前选择', 'rcp-primary');
            pick.title = '在 PS 里选中对象后点这里';
            pick.disabled = picking || busy;
            pick.onclick = function () { beginPick(rec, p); };
            row.appendChild(pick);

            var clr = iconButton('close', '清除绑定', 'rcp-clear');
            clr.disabled = busy || picking || !b;
            clr.onclick = function () { setBinding(rec.id, p.name, null); render(); };
            row.appendChild(clr);
            wrap.appendChild(row);
            if (p.objectFilter) {
                var query = objectQuery(rec, p);
                var filters = el('div', 'rcp-object-filters');
                var typeLabel = el('label', 'rcp-filter-label', '对象类型');
                var type = el('select', 'rcp-input'); type.id = 'rcp-type-' + rec.id + '-' + p.name; typeLabel.htmlFor = type.id;
                (p.objectTypes && p.objectTypes.length ? p.objectTypes : [{label:'全部类型',value:'all'}]).forEach(function (choice) {
                    var option = el('option', null, choice.label); option.value = choice.value; type.appendChild(option);
                }); type.value = query.type; type.disabled = busy || picking;
                var nameLabel = el('label', 'rcp-filter-label', '名称包含');
                var name = el('input', 'rcp-input'); name.type = 'text'; name.id = 'rcp-name-' + rec.id + '-' + p.name; nameLabel.htmlFor = name.id;
                name.value = query.name; name.placeholder = '输入名称关键词，可留空'; name.maxLength = 200; name.disabled = busy || picking;
                var search = iconButton('search', '按条件查找', 'rcp-primary');
                search.disabled = busy || picking || (query.type === 'all' && !query.name.trim());
                function changeQuery() {
                    query.type = type.value; query.name = name.value;
                    setBinding(rec.id, p.name, null); delete state.pickError[key];
                    slot.textContent = '未选取'; slot.className = 'rcp-slot rcp-unset'; slot.title = '';
                    search.disabled = busy || picking || (query.type === 'all' && !query.name.trim());
                    clr.disabled = true;
                    updateButtons();
                }
                type.onchange = changeQuery; name.oninput = changeQuery;
                search.onclick = function () { beginPick(rec, p, true); };
                var refreshTypes = iconButton('refresh', p.typesLoading ? '读取类型中…' : '刷新类型');
                refreshTypes.disabled = busy || picking || !!p.typesLoading; refreshTypes.onclick = function(){ loadObjectTypes(rec,p); render(); };
                filters.append(typeLabel, type, refreshTypes, nameLabel, name, search);
                filters.appendChild(el('div', 'rcp-filter-help', '类型含资源与原型分类；名称按关键词匹配。'));
                if (p.objectTypesLoaded === false && state.open[rec.id] && !root.classList.contains('rcp-collapsed') && !busy && !p.typesLoading) setTimeout(function(){ if (state.open[rec.id] && !root.classList.contains("rcp-collapsed") && state.recipes.indexOf(rec) >= 0) loadObjectTypes(rec,p); }, 0);
                wrap.appendChild(filters);
            }
        } else {
            var value = scalarValue(rec, p);
            var choices = p.choices || [];
            var inp = el(choices.length ? 'select' : p.multiline ? 'textarea' : 'input', 'rcp-input' + (p.kind === 'color' ? ' rcp-color' : ''));
            if (p.kind === 'color' && !/^#[0-9a-f]{6}$/i.test(String(value))) { value = p.def || '#4F83CC'; setBinding(rec.id, p.name, { value: value }); }
            inp.id = 'rcp-param-' + rec.id + '-' + p.name;
            lab.htmlFor = inp.id;
            if (p.multiline) inp.rows = 5;
            else if (!choices.length) {
                inp.type = p.kind === 'color' ? 'color' : (p.kind === 'number') ? 'number' : (p.kind === 'bool' ? 'checkbox' : 'text');
                if (p.kind === 'number') inp.step = 'any';
            }
            if (choices.length) {
                inp.appendChild(el('option', null, '请选择…'));
                inp.children[0].value = '';
                choices.forEach(function (choice) {
                    var option = el('option', null, choice.label); option.value = choice.value; inp.appendChild(option);
                });
            }
            inp.placeholder = p.help || '';
            if (anyRecipeRunning()) inp.disabled = true;
            if (p.kind === 'bool') inp.checked = /^(true|1|on)$/i.test(String(value));
            else inp.value = value;
            inp.oninput = inp.onchange = function () {
                setBinding(rec.id, p.name, { value: p.kind === 'bool' ? inp.checked : inp.value });
                updateButtons();
            };
            if (p.kind === "bool" && !choices.length) {
                wrap.className += " rcp-check-row";
                wrap.appendChild(inp);
            } else wrap.appendChild(inp);
            if (p.kind === 'color') {
                var hex = el('span', 'rcp-color-value', String(value).toUpperCase());
                wrap.appendChild(hex);
                var palette = el('div', 'rcp-palette');
                ['#4F83CC','#E45B5B','#49A879','#F0BC4D','#AD73D4','#F28D4B','#FFFFFF','#333333'].forEach(function (color) {
                    var swatch = el('button', 'rcp-swatch'); swatch.type = 'button'; swatch.style.backgroundColor = color;
                    swatch.title = color; swatch.setAttribute('aria-label', '选择颜色 ' + color); swatch.disabled = anyRecipeRunning();
                    swatch.onclick = function () { inp.value = color; inp.oninput(); };
                    palette.appendChild(swatch);
                });
                var saveColor = inp.oninput;
                inp.oninput = inp.onchange = function () { saveColor(); hex.textContent = inp.value.toUpperCase(); };
                wrap.appendChild(palette);
            }
        }

        if (p.help && !isObjectKind(p.kind)) {
            // 对象类的说明已经在 title 里，这里只给标量补一行
        }
        return wrap;
    }

    function renderCandidate(c) {
        var row = el('div', 'rcp-cand');
        var head = el('div', 'rcp-cand-head');
        var name = el('span', 'rcp-name', candidateTitle(c));
        name.title = c.name || '';
        head.appendChild(name);
        head.appendChild(el('span', 'rcp-lang', c.lang === 'python' ? 'PY' : 'C#'));
        row.appendChild(head);

        row.appendChild(el('div', 'rcp-source-name', '片段：' + (c.name || '(未命名)')));
        row.appendChild(el('span', 'rcp-status rcp-status-pending', '待整理'));

        var description = renderDescription('rcp-cand-desc',
            c.description || '未记录用途说明，请查看代码确认功能。');
        row.appendChild(description);
        if (c.tags && c.tags.length) {
            var tags = el('div', 'rcp-tags');
            c.tags.forEach(function (tag) {
                var chip = el('span', 'rcp-tag', tagLabels[tag] || tag);
                chip.title = tag;
                tags.appendChild(chip);
            });
            row.appendChild(tags);
        }

        if (c.codePreview) {
            var details = el('details', 'rcp-preview');
            details.appendChild(el('summary', null, '代码预览' + (c.previewTruncated ? '（部分）' : '')));
            details.appendChild(el('pre', null, c.codePreview));
            row.appendChild(details);
        }

        var actions = el('div', 'rcp-cand-actions');
        var s = el('span', 'rcp-stat');
        s.appendChild(el('span', 'rcp-ok', String(c.successCount || 0)));
        s.appendChild(document.createTextNode(' 次成功'));
        if (c.failureCount) s.appendChild(el('span', 'rcp-bad', ' · ' + c.failureCount + ' 次失败'));
        actions.appendChild(s);

        var view = iconButton('file', '查看详情');
        view.title = '查看用途说明和完整代码';
        view.onclick = function () { reveal({ snippetName: c.name }); };
        actions.appendChild(view);

        var btn = el('button', 'rcp-btn rcp-promote', '整理为配方');
        btn.title = '让 AI 把这段片段整理成带参数的配方';
        btn.onclick = function () {
            btn.disabled = true;
            send('recipe.promote', { snippetName: c.name }, function (r) {
                btn.disabled = false;
                if (r && r.ok === false) notice(false, r.error || '固化失败。');
                else notice(true, '已打开 Agent 并填入整理指令，请发送后由 AI 生成配方。');
                // 固化走的是一轮对话（AI 要给参数命名、写说明），
                // 结果由宿主推 recipe.changed 回来刷新，这里不自作主张改列表。
            });
        };
        actions.appendChild(btn);
        row.appendChild(actions);
        return row;
    }

    // ── 执行 ──

    function run(rec, action) {
        if (anyRecipeRunning() || parameterIssue(rec, action)) return;
        var study = state.study;

        var args = {};
        var b = state.bindings[rec.id] || {};
        (rec.params || []).forEach(function (p) {
            var v = b[p.name];
            if (isObjectKind(p.kind)) { if (v && !v.stale) args[p.name] = v.id; }
            else args[p.name] = scalarValue(rec, p, action);
        });

        state.running[rec.id] = true;
        state.open[rec.id] = true;           // 自动展开：执行中/结果直接可见，不再藏在折叠卡片里
        if (state.lastResult) delete state.lastResult[rec.id];
        render();

        send('recipe.run', { recipeId: rec.id, study: state.study, args: args, actionId: action ? action.id : null }, function (r) {
            clearTimeout(_runTimers[rec.id]);
            delete _runTimers[rec.id];
            state.running[rec.id] = false;
            state.hostBusy = false;
            if (study !== state.study) { render(); refresh(); return; }
            state.savedArgs = state.savedArgs || {};
            state.savedArgs[rec.id] = args;
            var ok = !!(r && r.ok);
            flash(rec.id, ok, (r && (r.text || r.error)) || (ok ? '执行完成。' : '执行失败。'));
            state.open[rec.id] = true;       // 保持展开，让结果消息留在卡片里
            render();
            // 计数由宿主那边落盘，刷一次拿最新的
            send('recipe.list', {}, function (r2) {
                if (r2 && r2.ok !== false) {
                    state.recipes = r2.recipes || state.recipes;
                    state.candidates = r2.candidates || state.candidates;
                    state.hostBusy = !!r2.busy;
                    render();
                }
            });
        });

        // 超时兜底：正常执行完宿主必回消息；若一直没回（宿主崩溃/PS 卡死），
        // 至少要恢复按钮，不能永远停在“执行中”。
        // 【10 分钟】重配方(STL→CATIA→cscript 染色)跑 3 分钟以上是常态,180 秒会误报超时。
        // 超时不清 pending:迟到的 recipe.run.result 仍会经 seq 配对回填真实结果。
        _runTimers[rec.id] = setTimeout(function () {
            if (state.running[rec.id]) {
                delete _runTimers[rec.id];
                state.running[rec.id] = false;
                if (study !== state.study) { render(); return; }
                flash(rec.id, false, '已等待 10 分钟仍未返回。执行可能仍在后台进行，完成后结果会自动补显在这里；重复点击执行会被拒绝。');
                state.open[rec.id] = true;
                render();
            }
        }, 600000);
    }

    function beginPick(rec, p, search) {
        if (anyRecipeRunning()) return;
        var query = objectQuery(rec, p);
        var signature = JSON.stringify(query);
        var key = rec.id + ':' + p.name;
        state.picking[key] = true;
        delete state.pickError[key];
        render();

        send('recipe.pickSelection',
            { recipeId: rec.id, param: p.name, multi: p.kind === 'objects', study: state.study, search: !!search, objectType: query.type, objectName: query.name },
            function (r) {
                clearTimeout(_pickTimers[key]);
                delete _pickTimers[key];
                delete state.picking[key];
                if (signature !== JSON.stringify(objectQuery(rec, p))) { render(); return; }
                if (!r || r.ok === false) {
                    state.pickError[key] = (r && r.error) || '取选择失败。';
                } else if ((r.study || null) !== state.study) {
                    state.pickError[key] = 'study 已切换，请重新选取对象。';
                } else {
                    state.pickError[key] = null;
                    setBinding(rec.id, p.name, {
                        id: r.id, name: r.name, type: r.objectType, count: r.count || 1
                    });
                }
                render();
            });

        // 超时兜底：宿主没响应时也要恢复按钮并给出提示
        _pickTimers[key] = setTimeout(function () {
            if (state.picking[key]) {
                delete _pickTimers[key];
                delete state.picking[key];
                state.pickError[key] = '取选择超时：宿主未响应。请确认 Process Simulate 已连接。';
                render();
            }
        }, 5000);
    }

    function flash(recipeId, ok, text) {
        if (!state.lastResult) state.lastResult = {};
        state.lastResult[recipeId] = { ok: ok, text: String(text), raw: !ok };
    }

    // ── 挂载 ──

    function notifySidebarLayout(open) {
        var width = 300;
        if (typeof window.getComputedStyle === 'function') {
            width = parseFloat(window.getComputedStyle(root).getPropertyValue('--rcp-w')) || width;
        }
        // CSS 像素转为宿主窗体像素；devicePixelRatio 包含 WebView 的 DPI / 页面缩放。
        send('recipe.sidebar', { open: open, width: width, pixelRatio: window.devicePixelRatio || 1 });
    }

    function mount(container, options) {
        var standalone = !!(options && options.standalone);
        root = el('div', 'rcp-root ' + (standalone ? 'rcp-standalone' : 'rcp-collapsed'));

        var head = el('div', 'rcp-head');
        head.appendChild(el('span', 'rcp-title', '配方'));

        var importBtn = iconButton('upload', '导入配方', 'rcp-import');
        importBtn.title = '导入配方；同名时可增加副本或更新已有配方';
        importBtn.onclick = function () {
            if (anyRecipeRunning()) { notice(false, '配方正在执行，请完成后再导入。'); return; }
            importBtn.disabled = true;
            send('recipe.import', {}, function (r) {
                importBtn.disabled = false;
                if (r && r.cancelled) return;
                notice(!!(r && r.ok), (r && (r.text || r.error)) || '导入失败。');
                if (r && r.ok) {
                    state.activeTab = 'recipes';
                    if (r.recipeId) { state.open[r.recipeId] = true; delete state.bindings[r.recipeId]; }
                    refresh();
                }
            });
        };
        head.appendChild(importBtn);

        var reload = iconButton('refresh', '刷新配方列表', 'rcp-reload');
        reload.onclick = refresh;
        head.appendChild(reload);

        root.appendChild(head);

        var tabs = el('div', 'rcp-tabs');
        tabs.setAttribute('role', 'tablist');
        tabs.setAttribute('aria-label', '配方分类');
        ['recipes', 'candidates'].forEach(function (tab) {
            var button = el('button', 'rcp-tab');
            button.type = 'button';
            button.id = 'rcp-tab-' + tab;
            button.setAttribute('role', 'tab');
            button.setAttribute('aria-controls', 'rcp-tab-panel');
            button.onclick = function () { selectTab(tab); };
            button.onkeydown = function (e) {
                var next;
                if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') next = tab === 'recipes' ? 'candidates' : 'recipes';
                else if (e.key === 'Home') next = 'recipes';
                else if (e.key === 'End') next = 'candidates';
                if (next) { e.preventDefault(); selectTab(next, true); }
            };
            tabButtons[tab] = button;
            tabs.appendChild(button);
        });
        root.appendChild(tabs);

        noticeEl = el('div', 'rcp-notice');
        noticeEl.hidden = true;
        root.appendChild(noticeEl);

        bodyEl = el('div', 'rcp-body');
        bodyEl.id = 'rcp-tab-panel';
        bodyEl.setAttribute('role', 'tabpanel');
        root.appendChild(bodyEl);
        updateTabs();

        container.appendChild(root);

        // 独立页面（小工具集合）整页展开，没有可收起的聊天区，不挂开关把手也不通知宿主调整宽度。
        if (!standalone) {
            // 展开/收起把手：独立于面板、固定在聊天区右侧垂直居中。
            // 展开/收起都在同一位置切换，避免“展开在中间、收起在左上角”的跳变。
            // 必须 append 在 root 之后，配合 .rcp-root.rcp-collapsed + .rcp-toggle 取位。
            var toggle = el('button', 'rcp-toggle', '⟨');
            toggle.title = '收起 / 展开配方栏';
            toggle.onclick = function () {
                root.classList.toggle('rcp-collapsed');
                var collapsed = root.classList.contains('rcp-collapsed');
                toggle.textContent = collapsed ? '⟨' : '⟩';
                notifySidebarLayout(!collapsed);
                if (!collapsed) render();
            };
            container.appendChild(toggle);

            // 页面重载后初始状态为收起，同步宿主以回收之前展开时增加的宽度。
            notifySidebarLayout(false);
        }
        refresh();
    }

    window.txRecipes = {
        open: function () {
            if (!root) return;
            if (root.classList.contains('rcp-standalone')) { refresh(); return; }
            root.classList.remove('rcp-collapsed');
            var toggle = document.querySelector('.rcp-toggle');
            if (toggle) toggle.textContent = '⟩';
            notifySidebarLayout(true);
            refresh();
        },
        mount: mount,
        refresh: refresh,
        onHostMessage: onHostMessage
    };
})();
