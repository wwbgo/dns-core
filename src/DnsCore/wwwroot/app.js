// DNS Core Server — 管理控制台脚本

const API_BASE = '/api/dns';
const CACHE_API = '/api/cache';
const QPS_API = '/api/qps';
const FORWARD_RULES_API = '/api/forward-rules';
const API_KEY_STORAGE = 'dnscore.apiKey';
const THEME_STORAGE = 'dnscore.theme';

let allRecords = [];
let editingRecord = null;
let editingSourceId = null;
let selectedRecordKeys = new Set();

// DOM 元素
const $ = {
    serverStatus: document.getElementById('serverStatus'),
    serverStatusPill: document.getElementById('serverStatusPill'),
    recordCount: document.getElementById('recordCount'),
    cacheEntries: document.getElementById('cacheEntries'),
    cacheHitRate: document.getElementById('cacheHitRate'),
    cacheHitRateUnit: document.getElementById('cacheHitRateUnit'),
    qpsSecond: document.getElementById('qpsSecond'),
    qpsSecondDetail: document.getElementById('qpsSecondDetail'),
    qpsMinute: document.getElementById('qpsMinute'),
    qpsHour: document.getElementById('qpsHour'),
    qpsDay: document.getElementById('qpsDay'),
    qpsTotal: document.getElementById('qpsTotal'),
    uptime: document.getElementById('uptime'),
    uptimeUnit: document.getElementById('uptimeUnit'),
    latencyAvgTop: document.getElementById('latencyAvgTop'),
    latencyAvg: document.getElementById('latencyAvg'),
    latencyMin: document.getElementById('latencyMin'),
    latencyMax: document.getElementById('latencyMax'),
    latencyP50: document.getElementById('latencyP50'),
    latencyP95: document.getElementById('latencyP95'),
    latencyP99: document.getElementById('latencyP99'),
    qpsTrend: document.getElementById('qpsTrend'),
    monitorPanel: document.getElementById('monitorPanel'),
    apiKeyBadge: document.getElementById('apiKeyBadge'),
    apiKeyBtn: document.getElementById('apiKeyBtn'),
    themeBtn: document.getElementById('themeBtn'),
    refreshBtn: document.getElementById('refreshBtn'),
    searchInput: document.getElementById('searchInput'),
    searchClear: document.getElementById('searchClear'),
    exactSearch: document.getElementById('exactSearch'),
    sourceFilter: document.getElementById('sourceFilter'),
    filterCount: document.getElementById('filterCount'),
    selectAllRecords: document.getElementById('selectAllRecords'),
    batchDeleteBtn: document.getElementById('batchDeleteBtn'),
    addRecordForm: document.getElementById('addRecordForm'),
    recordFormTitle: document.getElementById('recordFormTitle'),
    recordFormIcon: document.getElementById('recordFormIcon'),
    recordSubmitBtn: document.getElementById('recordSubmitBtn'),
    recordSubmitIcon: document.getElementById('recordSubmitIcon'),
    recordSubmitText: document.getElementById('recordSubmitText'),
    cancelEditBtn: document.getElementById('cancelEditBtn'),
    clearAllBtn: document.getElementById('clearAllBtn'),
    recordsTable: document.getElementById('recordsTable'),
    recordsBody: document.getElementById('recordsBody'),
    typeSelect: document.getElementById('type'),
    domainInput: document.getElementById('domain'),
    valueInput: document.getElementById('value'),
    weightInput: document.getElementById('weight'),
    weightField: document.getElementById('weightField'),
    valueHint: document.getElementById('valueHint'),
    toastHost: document.getElementById('toastHost'),

    // 上游配置
    upstreamForm: document.getElementById('upstreamForm'),
    upstreamState: document.getElementById('upstreamState'),
    enableUpstream: document.getElementById('enableUpstream'),
    upstreamFields: document.getElementById('upstreamFields'),
    serverChips: document.getElementById('serverChips'),
    serverInput: document.getElementById('serverInput'),
    addServerBtn: document.getElementById('addServerBtn'),
    raceMode: document.getElementById('raceMode'),
    raceHint: document.getElementById('raceHint'),
    upstreamTimeout: document.getElementById('upstreamTimeout'),
    upstreamWarn: document.getElementById('upstreamWarn'),
    resetUpstreamBtn: document.getElementById('resetUpstreamBtn'),
    saveUpstreamBtn: document.getElementById('saveUpstreamBtn'),
    effectiveBox: document.getElementById('effectiveBox'),
    effectiveList: document.getElementById('effectiveList'),
    orderLive: document.getElementById('orderLive'),

    // 顶部导航
    navItems: [...document.querySelectorAll('.nav-item[data-view]')],
    navUpstreamDot: document.getElementById('navUpstreamDot'),

    // hosts 导入
    hostsText: document.getElementById('hostsText'),
    hostsFileInput: document.getElementById('hostsFileInput'),
    hostsFileBtn: document.getElementById('hostsFileBtn'),
    hostsFileName: document.getElementById('hostsFileName'),
    hostsImportTtl: document.getElementById('hostsImportTtl'),
    importHostsTextBtn: document.getElementById('importHostsTextBtn'),
    hostsUrlInput: document.getElementById('hostsUrlInput'),
    importHostsUrlBtn: document.getElementById('importHostsUrlBtn'),
    hostsSourceForm: document.getElementById('hostsSourceForm'),
    sourceNameInput: document.getElementById('sourceNameInput'),
    sourceUrlInput: document.getElementById('sourceUrlInput'),
    sourceSyncIntervalInput: document.getElementById('sourceSyncIntervalInput'),
    sourceTtlInput: document.getElementById('sourceTtlInput'),
    sourceRemarkInput: document.getElementById('sourceRemarkInput'),
    sourceSubmitBtn: document.getElementById('sourceSubmitBtn'),
    sourceSubmitIcon: document.getElementById('sourceSubmitIcon'),
    sourceSubmitText: document.getElementById('sourceSubmitText'),
    sourceCancelEditBtn: document.getElementById('sourceCancelEditBtn'),
    hostsSourcesList: document.getElementById('hostsSourcesList'),

    // 域名转发规则
    forwardRuleForm: document.getElementById('forwardRuleForm'),
    forwardFormTitle: document.getElementById('forwardFormTitle'),
    forwardFormIcon: document.getElementById('forwardFormIcon'),
    forwardRuleCount: document.getElementById('forwardRuleCount'),
    forwardDomain: document.getElementById('forwardDomain'),
    forwardServerChips: document.getElementById('forwardServerChips'),
    forwardServerInput: document.getElementById('forwardServerInput'),
    addForwardServerBtn: document.getElementById('addForwardServerBtn'),
    forwardRemark: document.getElementById('forwardRemark'),
    forwardSubmitBtn: document.getElementById('forwardSubmitBtn'),
    forwardSubmitIcon: document.getElementById('forwardSubmitIcon'),
    forwardSubmitText: document.getElementById('forwardSubmitText'),
    cancelForwardEditBtn: document.getElementById('cancelForwardEditBtn'),
    forwardRulesBody: document.getElementById('forwardRulesBody')
};

const VIEW_STORAGE = 'dnscore.activeView';
const DETAILS_STORAGE = 'dnscore.monitorOpen';

// 上游配置的本地编辑状态；savedUpstream 用于"放弃修改"与脏检查
let upstreamServers = [];
let savedUpstream = null;

// 域名转发规则状态（独立于全局上游脏状态）
let forwardRules = [];
let forwardRuleServers = [];
let editingForwardRuleId = null;

// --- 初始化 ---------------------------------------------------------------
document.addEventListener('DOMContentLoaded', init);

function init() {
    restoreTheme();
    restoreStatsDetails();
    updateKeyBadge();
    bindEvents();
    restoreView();
    checkServerHealth();
    startAutoRefresh();
}

function bindEvents() {
    // 顶部导航：点击切换 + 方向键导航
    $.navItems.forEach(item => {
        item.addEventListener('click', () => activateView(item.dataset.view));
        item.addEventListener('keydown', handleNavKeydown);
    });

    $.apiKeyBtn.addEventListener('click', showApiKeyDialog);
    $.themeBtn.addEventListener('click', toggleTheme);
    $.refreshBtn.addEventListener('click', handleRefresh);
    $.searchInput.addEventListener('input', handleSearch);
    $.searchClear.addEventListener('click', clearSearch);
    $.exactSearch.addEventListener('change', handleSearch);
    $.sourceFilter.addEventListener('change', handleSearch);
    $.selectAllRecords.addEventListener('change', handleSelectAllRecords);
    $.batchDeleteBtn.addEventListener('click', handleBatchDelete);
    $.addRecordForm.addEventListener('submit', handleAddRecord);
    $.cancelEditBtn.addEventListener('click', resetRecordForm);
    $.clearAllBtn.addEventListener('click', handleClearAll);
    $.typeSelect.addEventListener('change', updateFormHints);
    $.recordsBody.addEventListener('click', handleRecordAction);
    updateFormHints();

    // 上游配置
    $.upstreamForm.addEventListener('submit', handleSaveUpstream);
    $.resetUpstreamBtn.addEventListener('click', () => applyUpstreamToForm(savedUpstream));
    $.enableUpstream.addEventListener('change', onUpstreamToggle);
    $.addServerBtn.addEventListener('click', () => addServerFromInput());
    $.raceMode.addEventListener('change', onRaceModeChange);

    // 回车添加服务器，而不是提交整个表单
    $.serverInput.addEventListener('keydown', e => {
        if (e.key === 'Enter') {
            e.preventDefault();
            addServerFromInput();
        }
    });

    // hosts 导入
    $.hostsFileBtn.addEventListener('click', () => $.hostsFileInput.click());
    $.hostsFileInput.addEventListener('change', handleHostsFileChange);
    $.importHostsTextBtn.addEventListener('click', handleHostsTextImport);
    $.importHostsUrlBtn.addEventListener('click', handleHostsUrlImport);
    $.hostsSourceForm.addEventListener('submit', handleAddHostsSource);
    $.sourceCancelEditBtn.addEventListener('click', resetHostsSourceForm);
    $.hostsSourcesList.addEventListener('click', handleHostsSourceAction);

    document.querySelectorAll('#upstreamForm .chip--add').forEach(btn => {
        btn.addEventListener('click', () => addServer(btn.dataset.ip));
    });

    // 域名转发规则
    $.forwardRuleForm.addEventListener('submit', handleSaveForwardRule);
    $.cancelForwardEditBtn.addEventListener('click', resetForwardRuleForm);
    $.addForwardServerBtn.addEventListener('click', () => addForwardServerFromInput());
    $.forwardServerInput.addEventListener('keydown', e => {
        if (e.key === 'Enter') {
            e.preventDefault();
            addForwardServerFromInput();
        }
    });
    document.querySelectorAll('.chip--forward-add').forEach(btn => {
        btn.addEventListener('click', () => addForwardServer(btn.dataset.forwardIp));
    });
    $.forwardRulesBody.addEventListener('click', handleForwardRuleAction);
    renderForwardServerChips();

    // 任何改动都触发脏检查，用于显示"未保存"提示
    ['change', 'input'].forEach(evt => {
        $.upstreamForm.addEventListener(evt, () => {
            if (savedUpstream) updateUpstreamDirtyState();
        });
    });
}

// --- 顶部导航视图 ---------------------------------------------------------
function restoreView() {
    const saved = localStorage.getItem(VIEW_STORAGE);
    const valid = $.navItems.some(item => item.dataset.view === saved);
    activateView(valid ? saved : 'monitor', { focus: false });
}

function activateView(viewId, options = {}) {
    const { focus = false } = options;
    const normalized = $.navItems.some(item => item.dataset.view === viewId) ? viewId : 'monitor';

    $.navItems.forEach(item => {
        const selected = item.dataset.view === normalized;
        item.classList.toggle('is-active', selected);

        if (selected) {
            item.setAttribute('aria-current', 'page');
        } else {
            item.removeAttribute('aria-current');
        }
    });

    document.querySelectorAll('.view[data-view]').forEach(view => {
        view.hidden = view.dataset.view !== normalized;
    });

    if (focus) {
        const activeItem = $.navItems.find(item => item.dataset.view === normalized);
        activeItem?.focus();
    }

    localStorage.setItem(VIEW_STORAGE, normalized);
    loadViewData(normalized);
}

function handleNavKeydown(e) {
    const index = $.navItems.indexOf(e.currentTarget);
    let next = null;

    switch (e.key) {
        case 'ArrowRight':
        case 'ArrowDown':
            next = (index + 1) % $.navItems.length;
            break;
        case 'ArrowLeft':
        case 'ArrowUp':
            next = (index - 1 + $.navItems.length) % $.navItems.length;
            break;
        case 'Home':
            next = 0;
            break;
        case 'End':
            next = $.navItems.length - 1;
            break;
        default:
            return;
    }

    e.preventDefault();
    activateView($.navItems[next].dataset.view, { focus: true });
}

/// 把记录数与未保存状态同步到顶部导航徽标上
function updateNavIndicators() {
    $.navUpstreamDot.hidden = $.upstreamWarn.hidden;
}

function getActiveView() {
    return $.navItems.find(item => item.classList.contains('is-active'))?.dataset.view || 'monitor';
}

async function loadViewData(viewId) {
    switch (viewId) {
        case 'monitor':
            await Promise.all([
                loadCacheStats(),
                loadQueryStats(),
                loadLatencyStats()
            ]);
            break;
        case 'records':
            await loadRecords(true);
            break;
        case 'hosts':
            await loadHostsSources();
            break;
        case 'upstream':
            await Promise.all([
                loadUpstreamSettings(),
                loadForwardRules(true)
            ]);
            break;
    }
}

async function refreshActiveView() {
    await checkServerHealth();

    const viewId = getActiveView();
    if (viewId === 'upstream' && !$.upstreamWarn.hidden) {
        return;
    }

    await loadViewData(viewId);
}

// --- 监控面板折叠状态 -----------------------------------------------------
// 折叠状态持久化：详细指标对多数场景是次要信息，用户收起后不应每次刷新又展开
function restoreStatsDetails() {
    if (!$.monitorPanel) return;

    const saved = localStorage.getItem(DETAILS_STORAGE);
    // 仅在明确存过 'closed' 时收起，默认展开
    $.monitorPanel.open = saved !== 'closed';

    $.monitorPanel.addEventListener('toggle', () => {
        localStorage.setItem(DETAILS_STORAGE, $.monitorPanel.open ? 'open' : 'closed');
    });
}

// --- QPS 迷你趋势图 -------------------------------------------------------
const QPS_TREND_POINTS = 12;

/// 用后端 recentSeconds 的尾部切片作为趋势源。
/// 不用前端自己按刷新周期累积：自动刷新是 30 秒一次，那样得到的
/// 相邻两点之间隔了 30 秒，画出来的"趋势"与真实每秒曲线无关。
function updateQpsTrend(perSecondSeries) {
    if (!Array.isArray(perSecondSeries) || perSecondSeries.length === 0) return;

    renderSparkline(perSecondSeries.slice(-QPS_TREND_POINTS));
}

/// 用纯 DOM 柱状条渲染 sparkline，不引入图表库也不用 canvas：
/// 数据点只有十几个，柱条方案能直接继承主题色与 prefers-reduced-motion。
function renderSparkline(values) {
    if (!$.qpsTrend) return;

    // 先规整为有限非负数：数组里出现 null/undefined/NaN 时，Math.max 会返回 NaN，
    // 进而让每根柱子的 height 都变成 "NaN%"，浏览器丢弃该声明、整张图塌成空白。
    const nums = values.map(v => {
        const n = Number(v);
        return Number.isFinite(n) && n > 0 ? n : 0;
    });

    const max = Math.max(...nums, 1);

    $.qpsTrend.innerHTML = nums.map(v => {
        // 有请求时至少给 8% 高度，否则 1 QPS 的柱子会看不见
        const pct = v === 0 ? 0 : Math.max(8, (v / max) * 100);
        return `<span class="spark__bar" style="height:${pct}%"></span>`;
    }).join('');
}

// --- 主题 -----------------------------------------------------------------
function restoreTheme() {
    const saved = localStorage.getItem(THEME_STORAGE);
    if (saved === 'dark' || saved === 'light') {
        document.documentElement.setAttribute('data-theme', saved);
    }
}

function toggleTheme() {
    const root = document.documentElement;
    const current = root.getAttribute('data-theme');
    const next = current === 'dark' ? 'light' : 'dark';
    root.setAttribute('data-theme', next);
    localStorage.setItem(THEME_STORAGE, next);
}

// --- API Key 管理 ---------------------------------------------------------
function getApiKey() {
    return sessionStorage.getItem(API_KEY_STORAGE) || '';
}

function setApiKey(key) {
    if (key) {
        sessionStorage.setItem(API_KEY_STORAGE, key);
    } else {
        sessionStorage.removeItem(API_KEY_STORAGE);
    }
    updateKeyBadge();
}

function updateKeyBadge() {
    const hasKey = !!getApiKey();
    $.apiKeyBadge.hidden = !hasKey;
}

function showApiKeyDialog() {
    const current = getApiKey();
    const msg = current
        ? '当前已配置 API Key。输入新的密钥可覆盖，留空可清除：'
        : '服务端已启用管理 API 鉴权。\n请输入配置的 DNSCORE_API_KEY 环境变量值：';

    const input = prompt(msg, current ? '●'.repeat(12) : '');
    if (input === null) return;

    const trimmed = input.trim();
    if (trimmed && trimmed !== '●'.repeat(12)) {
        setApiKey(trimmed);
        showToast('API Key 已更新', 'success');
    } else if (!trimmed && current) {
        setApiKey('');
        showToast('API Key 已清除', 'info');
    }
}

// --- 统一请求封装 ---------------------------------------------------------
// 401 去重：首屏会并发发出多个请求（记录 / 缓存 / 上游），
// 若每个都单独提示，用户会连续收到多个弹窗和多条错误 toast
let authPromptPending = false;

async function apiFetch(url, options = {}) {
    const headers = { ...options.headers };
    const apiKey = getApiKey();

    if (apiKey) {
        headers['X-Api-Key'] = apiKey;
    }

    const response = await fetch(url, { ...options, headers });

    if (response.status === 401 || response.status === 403) {
        if (!authPromptPending) {
            authPromptPending = true;
            showToast('管理 API 需要有效的 API Key', 'error');

            setTimeout(() => {
                showApiKeyDialog();
                authPromptPending = false;

                // 填入密钥后重新加载全部数据
                if (getApiKey()) refreshAll();
            }, 600);
        }
        throw new Error('Unauthorized');
    }

    return response;
}

/// 重新加载当前视图数据（用于填入密钥后的恢复）
function refreshAll() {
    refreshActiveView();
}

// --- 表单提示更新 ---------------------------------------------------------
function updateFormHints() {
    const type = $.typeSelect.value;

    const hints = {
        'A':     { domain: 'example.local 或 *.dev.local', value: '192.168.1.100', hint: 'IPv4 地址' },
        'AAAA':  { domain: 'example.local 或 *.dev.local', value: '2001:db8::1', hint: 'IPv6 地址' },
        'CNAME': { domain: 'www.example.local', value: 'target.example.local', hint: '目标域名（不含末尾点）' },
        'TXT':   { domain: 'example.local', value: 'v=spf1 include:_spf.google.com ~all', hint: '任意文本，自动分片' },
        'MX':    { domain: 'example.local', value: '10 mx1.example.local', hint: '优先级 + 空格 + 邮件服务器' },
        'NS':    { domain: 'example.local', value: 'ns1.example.local', hint: '名称服务器域名' },
        'SRV':   { domain: '_http._tcp.example.local', value: '10 60 80 web.example.local', hint: '优先级 权重 端口 目标' },
        'PTR':   { domain: '100.1.168.192.in-addr.arpa', value: 'example.local', hint: '反向解析目标域名' },
        'CAA':   { domain: 'example.local', value: '0 issue letsencrypt.org', hint: '标志 标签 值' }
    };

    const h = hints[type] || hints['A'];

    $.domainInput.placeholder = h.domain;
    $.valueInput.placeholder = h.value;
    $.valueHint.textContent = h.hint;

    const supportsWeight = type === 'A' || type === 'AAAA';
    $.weightField.hidden = !supportsWeight;
    if (!supportsWeight) $.weightInput.value = '1';
}

// --- 健康检查 & 缓存统计 --------------------------------------------------
/// 更新顶栏状态指示灯。状态类挂在 pill 上（而非文字节点），
/// 这样圆点与底色能一起变色，且不会覆盖 pill 自身的布局类。
function setServerStatus(text, state) {
    $.serverStatus.textContent = text;

    const pill = $.serverStatusPill;
    if (!pill) return;

    pill.classList.remove('is-loading', 'is-healthy', 'is-error');
    if (state) pill.classList.add(`is-${state}`);
}

/// 写入卡片第三行的单位文本。
/// 无数据时传空串而不是隐藏元素：第三行高度由 grid 固定，
/// 清空文本即可，既不会让卡片塌陷，也避免显示成"— %"。
function setUnit(el, text) {
    if (el) el.textContent = text;
}

async function checkServerHealth() {
    try {
        const response = await fetch('/health');
        const data = await response.json();

        if (response.ok && data.status === 'Healthy') {
            setServerStatus('正常运行', 'healthy');
        } else {
            throw new Error('Server unhealthy');
        }
    } catch (error) {
        setServerStatus('离线', 'error');
        showToast('无法连接到服务器', 'error');
    }
}

// --- DNS 请求量统计 -------------------------------------------------------
async function loadQueryStats() {
    try {
        const response = await apiFetch(QPS_API);
        if (!response.ok) throw new Error(`HTTP ${response.status}`);

        const stats = await response.json();

        // 各时间窗口的聚合值现在由后端直接给出。
        // 之前前端把 last24Hours 数组求和当"最近一天"，而那个数组按小时分桶、
        // 且当前小时的数据要等跨小时才写入，于是这项长期显示 0。
        const n = v => (v ?? 0).toLocaleString();

        $.qpsSecond.textContent = n(stats.perSecond);
        if ($.qpsSecondDetail) $.qpsSecondDetail.textContent = n(stats.perSecond);
        $.qpsMinute.textContent = n(stats.perMinute);
        $.qpsHour.textContent = n(stats.perHour);
        $.qpsDay.textContent = n(stats.perDay);
        $.qpsTotal.textContent = n(stats.totalQueries);

        updateQpsTrend(stats.recentSeconds);

        // 运行时长
        if ($.uptime && stats.uptimeSeconds !== undefined) {
            const up = formatUptime(stats.uptimeSeconds);
            $.uptime.textContent = up.value;
            setUnit($.uptimeUnit, up.unit);
        }
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.warn('加载查询统计失败:', error);
        }
        ['qpsSecond', 'qpsSecondDetail', 'qpsMinute', 'qpsHour', 'qpsDay', 'qpsTotal', 'uptime']
            .forEach(id => { if ($[id]) $[id].textContent = '—'; });
        setUnit($.uptimeUnit, '');
    }
}

async function loadLatencyStats() {
    try {
        const response = await apiFetch(`${QPS_API}/latency`);
        if (!response.ok) throw new Error(`HTTP ${response.status}`);

        const stats = await response.json();

        // 格式化延迟为毫秒，保留2位小数
        const formatMs = (ms) => ms !== null && ms !== undefined ? ms.toFixed(2) : '—';

        const avgMs = formatMs(stats.averageMs);

        // 更新顶部卡片和详细面板
        if ($.latencyAvgTop) $.latencyAvgTop.textContent = avgMs;
        $.latencyAvg.textContent = avgMs;
        $.latencyMin.textContent = formatMs(stats.minMs);
        $.latencyMax.textContent = formatMs(stats.maxMs);
        $.latencyP50.textContent = formatMs(stats.p50Ms);
        $.latencyP95.textContent = formatMs(stats.p95Ms);
        $.latencyP99.textContent = formatMs(stats.p99Ms);
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.warn('加载延迟统计失败:', error);
        }
        ['latencyAvg', 'latencyMin', 'latencyMax', 'latencyP50', 'latencyP95', 'latencyP99']
            .forEach(id => { if ($[id]) $[id].textContent = '—'; });
    }
}

/// 把秒数拆成 { value, unit } 两部分，只取最大的一个单位。
/// 不再返回「3小时 25分」这种复合串：数值行与单位行分离后，
/// 复合单位无法归到第三行，会让这张卡片与同组其他卡片结构不一致。
/// 小数保留一位，避免"3小时"丢掉将近一小时的信息。
function formatUptime(seconds) {
    if (!Number.isFinite(seconds) || seconds < 0) {
        return { value: '—', unit: '' };
    }

    const units = [
        { limit: 86400, label: '天' },
        { limit: 3600,  label: '小时' },
        { limit: 60,    label: '分' }
    ];

    for (const { limit, label } of units) {
        if (seconds >= limit) {
            const n = seconds / limit;
            // 判断的必须是保留一位后的结果，而不是原始值：
            // 90000 秒 = 1.0416 天，原始值非整数但 toFixed(1) 得到 "1.0"，
            // 若按原始值判断就会显示成"1.0 天"而不是"1 天"
            const rounded = Math.round(n * 10) / 10;
            const text = Number.isInteger(rounded) ? String(rounded) : rounded.toFixed(1);
            return { value: text, unit: label };
        }
    }

    return { value: String(Math.floor(seconds)), unit: '秒' };
}

async function loadCacheStats() {
    try {
        const response = await apiFetch(`${CACHE_API}/stats`);
        if (!response.ok) throw new Error('Cache API error');

        const stats = await response.json();

        $.cacheEntries.textContent = stats.activeEntries?.toLocaleString() ?? '—';

        // 单位归到第三行，与其它卡片结构一致；
        // 无数据时连同单位一起隐藏，否则会显示成"— %"
        const hasRate = stats.hitRate != null && stats.hitRate >= 0;
        $.cacheHitRate.textContent = hasRate ? (stats.hitRate * 100).toFixed(1) : '—';
        setUnit($.cacheHitRateUnit, hasRate ? '%' : '');
    } catch (error) {
        console.warn('加载缓存统计失败:', error);
        $.cacheEntries.textContent = '—';
        $.cacheHitRate.textContent = '—';
        setUnit($.cacheHitRateUnit, '');
    }
}

// --- Hosts 导入 ----------------------------------------------------------
async function loadHostsSources() {
    try {
        const response = await apiFetch('/api/hosts/sources');
        if (!response.ok) throw new Error(`HTTP ${response.status}`);

        const sources = await response.json();
        renderHostsSources(sources);
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('加载 hosts 来源失败:', error);
            $.hostsSourcesList.innerHTML = '<div class="source-item">加载失败</div>';
        }
    }
}

function renderHostsSources(sources) {
    if (!Array.isArray(sources) || sources.length === 0) {
        $.hostsSourcesList.innerHTML = '<div class="source-item">暂无保存的 hosts URL 来源</div>';
        return;
    }

    $.hostsSourcesList.innerHTML = sources.map(source => {
        const lastSync = source.lastSyncedAtUtc
            ? new Date(source.lastSyncedAtUtc).toLocaleString()
            : '尚未同步';
        const syncError = source.lastSyncError
            ? ` · ${escapeHtml(source.lastSyncError)}`
            : '';
        const paused = Boolean(source.paused);
        const remark = source.remark
            ? `<span class="source-item__remark">${escapeHtml(source.remark)}</span>`
            : '';

        return `
        <div class="source-item" role="listitem" data-id="${escapeHtml(source.id)}">
            <div class="source-item__main">
                <span class="source-item__name">${escapeHtml(source.name)}</span>
                <span class="source-item__url">${escapeHtml(source.url)}</span>
                <span class="source-item__meta">
                    每 ${Number(source.syncIntervalMinutes) || 60} 分钟同步 · TTL ${Number(source.ttl) || 3600}s · ${paused ? '已暂停' : '同步中'} · 最后同步: ${lastSync}${syncError}
                </span>
                ${remark}
            </div>
            <div class="source-item__actions">
                <button type="button" class="btn btn--sm btn--secondary" data-action="edit"
                        data-id="${escapeHtml(source.id)}"
                        data-name="${escapeHtml(source.name)}"
                        data-url="${escapeHtml(source.url)}"
                        data-interval="${escapeHtml(String(source.syncIntervalMinutes || 60))}"
                        data-ttl="${escapeHtml(String(source.ttl || 3600))}"
                        data-remark="${escapeHtml(source.remark || '')}">
                    <svg aria-hidden="true"><use href="#i-edit"/></svg>
                    <span>编辑</span>
                </button>
                <button type="button" class="btn btn--sm btn--secondary" data-action="pause"
                        data-id="${escapeHtml(source.id)}" data-paused="${paused}">
                    <svg aria-hidden="true"><use href="${paused ? '#i-play' : '#i-pause'}"/></svg>
                    <span>${paused ? '恢复' : '暂停'}</span>
                </button>
                <button type="button" class="btn btn--sm btn--secondary" data-action="import"
                        data-id="${escapeHtml(source.id)}">
                    <svg aria-hidden="true"><use href="#i-upload"/></svg>
                    <span>导入</span>
                </button>
                <button type="button" class="btn btn--sm btn--danger-ghost" data-action="clear"
                        data-id="${escapeHtml(source.id)}" data-name="${escapeHtml(source.name)}">
                    <svg aria-hidden="true"><use href="#i-trash"/></svg>
                    <span>清理记录</span>
                </button>
                <button type="button" class="btn btn--sm btn--danger-ghost" data-action="delete"
                        data-id="${escapeHtml(source.id)}" data-name="${escapeHtml(source.name)}">
                    <svg aria-hidden="true"><use href="#i-trash"/></svg>
                    <span>删除</span>
                </button>
            </div>
        </div>`;
    }).join('');
}

function handleHostsFileChange(event) {
    const file = event.target.files?.[0];
    if (!file) return;

    const reader = new FileReader();
    reader.onload = () => {
        $.hostsText.value = String(reader.result ?? '');
        $.hostsFileName.textContent = file.name;
    };
    reader.readAsText(file);
    event.target.value = '';
}

async function handleHostsTextImport() {
    const text = $.hostsText.value.trim();
    if (!text) {
        showToast('请粘贴 hosts 内容或选择文件', 'error');
        return;
    }

    await importHosts({ text, ttl: hostsImportTtl() });
}

async function handleHostsUrlImport() {
    const url = $.hostsUrlInput.value.trim();
    if (!url) {
        showToast('请输入 hosts URL', 'error');
        return;
    }

    await importHosts({ url, ttl: hostsImportTtl() });
}

function hostsImportTtl() {
    const ttl = parseInt($.hostsImportTtl.value, 10);
    return Number.isFinite(ttl) && ttl > 0 ? ttl : 3600;
}

async function importHosts(payload) {
    try {
        const response = await apiFetch('/api/hosts/import', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });

        if (!response.ok) {
            const error = await response.json().catch(() => ({}));
            throw new Error(error.error || `HTTP ${response.status}`);
        }

        const result = await response.json();
        showToast(`导入 ${result.imported} 条，跳过重复 ${result.skippedDuplicates} 条`, 'success');
        await loadRecords(true);
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('导入 hosts 失败:', error);
            showToast(`导入失败: ${error.message}`, 'error');
        }
    }
}

async function handleAddHostsSource(event) {
    event.preventDefault();

    const payload = {
        name: $.sourceNameInput.value.trim(),
        url: $.sourceUrlInput.value.trim(),
        syncIntervalMinutes: parseInt($.sourceSyncIntervalInput.value, 10) || 60,
        ttl: parseInt($.sourceTtlInput.value, 10) || 3600,
        remark: $.sourceRemarkInput.value.trim() || null
    };

    if (!payload.name || !payload.url) {
        showToast('请填写名称和 URL', 'error');
        return;
    }

    if (payload.syncIntervalMinutes < 1 || payload.syncIntervalMinutes > 10080) {
        showToast('同步周期必须在 1–10080 分钟之间', 'error');
        return;
    }

    if (payload.ttl < 1) {
        showToast('TTL 必须为正整数', 'error');
        return;
    }

    try {
        const editing = editingSourceId;
        const url = editing
            ? `/api/hosts/sources/${encodeURIComponent(editing)}`
            : '/api/hosts/sources';
        const method = editing ? 'PUT' : 'POST';

        const response = await apiFetch(url, {
            method,
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });

        if (!response.ok) {
            const error = await response.json().catch(() => ({}));
            throw new Error(error.error || `HTTP ${response.status}`);
        }

        showToast(editing ? 'hosts URL 来源已更新' : 'hosts URL 来源已添加', 'success');
        resetHostsSourceForm();
        await loadHostsSources();
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error(editingSourceId ? '更新 hosts 来源失败:' : '添加 hosts 来源失败:', error);
            showToast(editingSourceId ? '更新失败' : '添加失败', 'error');
        }
    }
}

function setHostsSourceFormMode(mode) {
    const editing = mode === 'edit';

    $.sourceSubmitText.textContent = editing ? '保存修改' : '添加来源';
    $.sourceSubmitIcon.setAttribute('href', editing ? '#i-check' : '#i-plus');
    $.sourceCancelEditBtn.hidden = !editing;
}

function resetHostsSourceForm() {
    editingSourceId = null;
    $.hostsSourceForm.reset();
    $.sourceSyncIntervalInput.value = '60';
    $.sourceTtlInput.value = '3600';
    setHostsSourceFormMode('add');
}

async function handleHostsSourceAction(event) {
    const button = event.target.closest('button[data-action]');
    if (!button) return;

    if (button.dataset.action === 'edit') {
        editingSourceId = button.dataset.id;
        $.sourceNameInput.value = button.dataset.name || '';
        $.sourceUrlInput.value = button.dataset.url || '';
        $.sourceSyncIntervalInput.value = button.dataset.interval || '60';
        $.sourceTtlInput.value = button.dataset.ttl || '3600';
        $.sourceRemarkInput.value = button.dataset.remark || '';
        setHostsSourceFormMode('edit');
        return;
    }

    if (button.dataset.action === 'pause') {
        const id = button.dataset.id;
        const paused = button.dataset.paused !== 'true';

        try {
            const response = await apiFetch(`/api/hosts/sources/${encodeURIComponent(id)}`, {
                method: 'PATCH',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ paused })
            });

            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            showToast(paused ? '来源已暂停同步' : '来源已恢复同步', 'success');
            await loadHostsSources();
        } catch (error) {
            if (error.message !== 'Unauthorized') {
                console.error('切换 hosts 来源同步状态失败:', error);
                showToast('切换同步状态失败', 'error');
            }
        }
        return;
    }

    if (button.dataset.action === 'import') {
        const id = button.dataset.id;
        if (!id) return;

        try {
            const response = await apiFetch(`/api/hosts/sources/${encodeURIComponent(id)}/import`, {
                method: 'POST'
            });

            if (!response.ok) {
                const error = await response.json().catch(() => ({}));
                throw new Error(error.error || `HTTP ${response.status}`);
            }

            const result = await response.json();
            showToast(`导入 ${result.imported} 条，跳过重复 ${result.skippedDuplicates} 条`, 'success');
            await Promise.all([loadRecords(true), loadHostsSources()]);
        } catch (error) {
            if (error.message !== 'Unauthorized') {
                console.error('导入 hosts 来源失败:', error);
                showToast(`导入失败: ${error.message}`, 'error');
            }
        }
        return;
    }

    if (button.dataset.action === 'clear') {
        const id = button.dataset.id;
        if (!id || button.disabled) return;
        const name = button.dataset.name || '此来源';
        if (!confirm(`确定清理“${name}”导入的记录吗？其他来源共享的记录会保留。来源配置及同步状态不变，下次同步会重新导入。`)) return;

        button.disabled = true;
        button.setAttribute('aria-busy', 'true');
        try {
            const response = await apiFetch(`/api/hosts/sources/${encodeURIComponent(id)}/clear`, {
                method: 'POST'
            });
            if (!response.ok) {
                const error = await response.json().catch(() => ({}));
                throw new Error(error.error || `HTTP ${response.status}`);
            }

            const result = await response.json();
            if (result.errors?.length) {
                showToast(`已清理 ${result.removed} 条，保留共享 ${result.retained} 条，失败 ${result.errors.length} 条: ${result.errors[0]}`, 'error');
            } else {
                showToast(`已清理 ${result.removed} 条，保留共享 ${result.retained} 条`, 'success');
            }
            await Promise.all([loadRecords(true), loadHostsSources()]);
        } catch (error) {
            if (error.message !== 'Unauthorized') {
                console.error('清理 hosts 来源记录失败:', error);
                showToast(`清理失败: ${error.message}`, 'error');
            }
        } finally {
            button.disabled = false;
            button.removeAttribute('aria-busy');
        }
        return;
    }

    if (button.dataset.action === 'delete') {
        const id = button.dataset.id;
        if (!id || button.disabled) return;
        const name = button.dataset.name || '此来源';
        if (!confirm(`确定删除“${name}”并清理其导入的记录吗？其他来源共享的记录会保留。`)) return;

        button.disabled = true;
        button.setAttribute('aria-busy', 'true');
        try {
            const response = await apiFetch(`/api/hosts/sources/${encodeURIComponent(id)}`, {
                method: 'DELETE'
            });

            if (!response.ok) {
                const error = await response.json().catch(() => ({}));
                throw new Error(error.error || `HTTP ${response.status}`);
            }
            showToast('来源已删除，相关记录已清理，共享记录保留', 'success');
            if (editingSourceId === id) resetHostsSourceForm();
            await Promise.all([loadRecords(true), loadHostsSources()]);
        } catch (error) {
            if (error.message !== 'Unauthorized') {
                console.error('删除 hosts 来源失败:', error);
                showToast(`删除失败: ${error.message}`, 'error');
                await Promise.all([loadRecords(true), loadHostsSources()]);
            }
        } finally {
            button.disabled = false;
            button.removeAttribute('aria-busy');
        }
    }
}

// --- 上游 DNS 配置 --------------------------------------------------------
async function loadUpstreamSettings() {
    try {
        const response = await apiFetch('/api/upstream');
        if (!response.ok) throw new Error(`HTTP ${response.status}`);

        const status = await response.json();
        savedUpstream = status;
        applyUpstreamToForm(status);
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('加载上游配置失败:', error);
            $.upstreamState.textContent = '加载失败';
        }
    }
}

function applyUpstreamToForm(status) {
    if (!status) return;

    $.enableUpstream.checked = status.enableUpstreamDnsQuery;
    $.raceMode.value = String(status.raceUpstreams);
    $.upstreamTimeout.value = status.timeoutMilliseconds;
    upstreamServers = [...(status.upstreamDnsServers || [])];

    renderServerChips();
    onUpstreamToggle();
    onRaceModeChange();
    renderEffective(status);
    updateUpstreamDirtyState();
}

function renderEffective(status) {
    const list = status.effectiveServers || [];

    if (list.length === 0) {
        $.effectiveBox.hidden = true;
        return;
    }

    $.effectiveBox.hidden = false;
    // 未显式配置时说明这些地址来自系统探测，需要讲清来源
    const suffix = status.usingSystemDns ? '（自动探测的系统 DNS）' : '';
    $.effectiveList.textContent = list.join(' · ') + suffix;
}

function onUpstreamToggle() {
    $.upstreamFields.disabled = !$.enableUpstream.checked;
    // 禁用态会影响拖拽可用性，需重绘标签
    renderServerChips();
}

function onRaceModeChange() {
    const isRace = $.raceMode.value === 'true';
    $.raceHint.textContent = isRace
        ? '并行模式下列表顺序不影响结果，但每次查询都会打所有上游'
        : '顺序模式下列表次序即优先级，可拖拽标签调整';
    // 顺序模式才显示优先级序号
    renderServerChips();
}

function renderServerChips() {
    const isSequential = $.raceMode.value === 'false';

    // 顺序模式下可拖拽调整优先级；并行模式下顺序不影响结果，故不提供拖拽
    const draggable = isSequential && !$.upstreamFields.disabled && upstreamServers.length > 1;

    $.serverChips.innerHTML = upstreamServers.map((ip, i) => {
        const safeIp = escapeHtml(ip);
        const pos = `第 ${i + 1} 项，共 ${upstreamServers.length} 项`;

        return `
        <span class="chip${draggable ? ' chip--draggable' : ''}" role="listitem"
              data-ip="${safeIp}" data-index="${i}"
              ${draggable ? `tabindex="0" aria-label="${safeIp}，${pos}。按 Alt 加方向键可调整顺序"` : ''}>
            ${draggable ? '<span class="chip__grip" aria-hidden="true"><svg><use href="#i-grip"/></svg></span>' : ''}
            ${isSequential ? `<span class="chip__order" title="优先级 ${i + 1}">${i + 1}</span>` : ''}
            <span class="chip__text">${safeIp}</span>
            <button type="button" class="chip__del" data-ip="${safeIp}"
                    aria-label="移除 ${safeIp}">
                <svg aria-hidden="true"><use href="#i-x"/></svg>
            </button>
        </span>`;
    }).join('');

    $.serverChips.querySelectorAll('.chip__del').forEach(btn => {
        btn.addEventListener('click', () => removeServer(btn.dataset.ip));
    });

    if (draggable) {
        bindChipReorder();
    }

    syncQuickAddButtons();
}

/// 同步快捷添加按钮的可用状态。
/// 必须独立于 renderServerChips 的空列表分支：此前空列表会提前 return，
/// 导致删掉最后一个服务器后快捷项一直是禁用状态、无法再添加。
function syncQuickAddButtons() {
    const enabled = $.enableUpstream.checked;

    document.querySelectorAll('#upstreamForm .chip--add').forEach(b => {
        b.disabled = !enabled || upstreamServers.includes(b.dataset.ip);
    });
}

function addServerFromInput() {
    const value = $.serverInput.value.trim();
    if (!value) return;

    if (addServer(value)) {
        $.serverInput.value = '';
        $.serverInput.setAttribute('aria-invalid', 'false');
    }
}

function addServer(ip) {
    const value = (ip || '').trim();

    if (!isValidIp(value)) {
        showToast(`无效的 IP 地址: ${value}`, 'error');
        $.serverInput.setAttribute('aria-invalid', 'true');
        return false;
    }

    if (upstreamServers.includes(value)) {
        showToast(`${value} 已在列表中`, 'info');
        return false;
    }

    // 前端先挡掉指向本机的地址，服务端也会再校验一次
    if (isLoopback(value)) {
        showToast('不能将上游指向本机地址，会形成查询环路', 'error');
        return false;
    }

    if (upstreamServers.length >= 16) {
        showToast('上游服务器最多 16 个', 'error');
        return false;
    }

    upstreamServers.push(value);
    renderServerChips();
    updateUpstreamDirtyState();
    return true;
}

function removeServer(ip) {
    upstreamServers = upstreamServers.filter(s => s !== ip);
    renderServerChips();
    updateUpstreamDirtyState();
}

// --- 上游顺序拖拽排序 ------------------------------------------------------
// 顺序模式下列表次序即查询优先级，因此需要能调整顺序。
// 使用 Pointer Events 而非 HTML5 drag-and-drop：后者在移动端基本不可用，
// 前者同一套代码即可覆盖鼠标与触摸。

/// 把 from 位置的元素移到 to 位置
function moveServer(from, to) {
    if (from === to || from < 0 || to < 0 ||
        from >= upstreamServers.length || to >= upstreamServers.length) {
        return false;
    }

    const next = [...upstreamServers];
    const [item] = next.splice(from, 1);
    next.splice(to, 0, item);
    upstreamServers = next;
    return true;
}

/// 按指针位置找出应插入的目标下标。
/// 标签会换行排布，因此先按行（y）筛选，再在行内按 x 判断插入点。
function findDropIndex(clientX, clientY, draggedIndex) {
    const chips = [...$.serverChips.querySelectorAll('.chip')];
    if (chips.length === 0) return draggedIndex;

    let best = null;
    let bestDist = Infinity;

    chips.forEach((chip, i) => {
        const r = chip.getBoundingClientRect();
        // 垂直方向到该标签所在行的距离（行内为 0）
        const dy = clientY < r.top ? r.top - clientY
                 : clientY > r.bottom ? clientY - r.bottom : 0;
        const cx = r.left + r.width / 2;
        const dx = Math.abs(clientX - cx);
        // 行优先：dy 权重远大于 dx
        const dist = dy * 1000 + dx;

        if (dist < bestDist) {
            bestDist = dist;
            const after = clientX > cx && dy === 0;
            best = after ? i + 1 : i;
        }
    });

    if (best === null) return draggedIndex;

    // 目标下标要换算成"移除被拖项后"的插入位置
    let target = best;
    if (best > draggedIndex) target = best - 1;
    return Math.max(0, Math.min(upstreamServers.length - 1, target));
}

function bindChipReorder() {
    $.serverChips.querySelectorAll('.chip--draggable').forEach(chip => {
        chip.addEventListener('pointerdown', onChipPointerDown);
        chip.addEventListener('keydown', onChipKeydown);
    });
}

function onChipPointerDown(e) {
    // 点删除按钮时不启动拖拽
    if (e.target.closest('.chip__del')) return;
    // 只响应主键/单指
    if (e.button !== undefined && e.button !== 0) return;

    const chip = e.currentTarget;
    const fromIndex = Number(chip.dataset.index);
    const startX = e.clientX;
    const startY = e.clientY;

    let dragging = false;
    let targetIndex = fromIndex;

    // 捕获指针，确保移出元素后仍能收到事件
    try { chip.setPointerCapture(e.pointerId); } catch { /* 忽略 */ }

    const onMove = ev => {
        // 超过阈值才认定为拖拽，避免与普通点击/聚焦冲突
        if (!dragging) {
            if (Math.hypot(ev.clientX - startX, ev.clientY - startY) < 5) return;
            dragging = true;
            chip.classList.add('is-dragging');
            $.serverChips.classList.add('is-reordering');
        }

        targetIndex = findDropIndex(ev.clientX, ev.clientY, fromIndex);
        paintDropTarget(fromIndex, targetIndex);
    };

    const onUp = () => {
        chip.removeEventListener('pointermove', onMove);
        chip.removeEventListener('pointerup', onUp);
        chip.removeEventListener('pointercancel', onUp);
        try { chip.releasePointerCapture(e.pointerId); } catch { /* 忽略 */ }

        clearDropTarget();
        $.serverChips.classList.remove('is-reordering');
        chip.classList.remove('is-dragging');

        if (!dragging) return;

        if (moveServer(fromIndex, targetIndex)) {
            renderServerChips();
            updateUpstreamDirtyState();
            announceOrder(upstreamServers[targetIndex], targetIndex);
            // 重绘后把焦点还给被移动的标签，便于连续调整
            focusChipAt(targetIndex);
        }
    };

    chip.addEventListener('pointermove', onMove);
    chip.addEventListener('pointerup', onUp);
    chip.addEventListener('pointercancel', onUp);
}

/// 键盘调序：Alt + 方向键。
/// 不占用裸方向键，避免与页面滚动、以及标签页的方向键导航冲突。
function onChipKeydown(e) {
    const from = Number(e.currentTarget.dataset.index);
    let to = null;

    if (e.altKey && (e.key === 'ArrowLeft' || e.key === 'ArrowUp')) {
        to = from - 1;
    } else if (e.altKey && (e.key === 'ArrowRight' || e.key === 'ArrowDown')) {
        to = from + 1;
    } else if (e.key === 'Delete' || e.key === 'Backspace') {
        e.preventDefault();
        removeServer(e.currentTarget.dataset.ip);
        return;
    } else {
        return;
    }

    e.preventDefault();

    if (moveServer(from, to)) {
        const ip = upstreamServers[to];
        renderServerChips();
        updateUpstreamDirtyState();
        announceOrder(ip, to);
        focusChipAt(to);
    }
}

function focusChipAt(index) {
    const chip = $.serverChips.querySelector(`.chip[data-index="${index}"]`);
    if (chip && typeof chip.focus === 'function') chip.focus();
}

/// 在目标位置显示插入指示条
function paintDropTarget(fromIndex, targetIndex) {
    clearDropTarget();

    if (fromIndex === targetIndex) return;

    const chip = $.serverChips.querySelector(`.chip[data-index="${targetIndex}"]`);
    if (!chip) return;

    chip.classList.add(targetIndex > fromIndex ? 'is-drop-after' : 'is-drop-before');
}

function clearDropTarget() {
    $.serverChips.querySelectorAll('.is-drop-before, .is-drop-after').forEach(el => {
        el.classList.remove('is-drop-before', 'is-drop-after');
    });
}

/// 顺序变化对读屏用户不可见，需显式播报
function announceOrder(ip, index) {
    if (!$.orderLive) return;
    $.orderLive.textContent = `${ip} 已移到第 ${index + 1} 位，共 ${upstreamServers.length} 项`;
}

function isValidIp(value) {
    if (!value) return false;

    // IPv4：必须四段完整写法。
    // 不能只靠"能解析"判断——inet_aton 简写会把 223.5.5 当成 223.5.0.5，
    // 少打一位就静默指向另一台服务器。
    if (value.indexOf(':') === -1) {
        const parts = value.split('.');
        if (parts.length !== 4) return false;

        return parts.every(p => {
            if (!/^\d{1,3}$/.test(p)) return false;
            if (p.length > 1 && p.startsWith('0')) return false;
            return Number(p) <= 255;
        });
    }

    // IPv6：交给浏览器的 URL 解析器判断，避免自己写易错的正则。
    // 仅凭字符集正则会放过 "::::" 这类非法串。
    try {
        return new URL(`http://[${value}]/`).hostname.startsWith('[');
    } catch {
        return false;
    }
}

function isLoopback(value) {
    const normalized = (value || '').trim().toLowerCase();
    return normalized.startsWith('127.')
        || normalized === '::1'
        || normalized === '0.0.0.0'
        || normalized === '::'
        || normalized.startsWith('::ffff:127.')
        || normalized === '::ffff:0.0.0.0'
        || normalized.startsWith('::ffff:7f');
}

function collectUpstreamForm() {
    return {
        enableUpstreamDnsQuery: $.enableUpstream.checked,
        upstreamDnsServers: [...upstreamServers],
        raceUpstreams: $.raceMode.value === 'true',
        timeoutMilliseconds: parseInt($.upstreamTimeout.value, 10) || 3000
    };
}

function updateUpstreamDirtyState() {
    if (!savedUpstream) return;

    const current = collectUpstreamForm();
    const dirty =
        current.enableUpstreamDnsQuery !== savedUpstream.enableUpstreamDnsQuery ||
        current.raceUpstreams !== savedUpstream.raceUpstreams ||
        current.timeoutMilliseconds !== savedUpstream.timeoutMilliseconds ||
        current.upstreamDnsServers.join(',') !== (savedUpstream.upstreamDnsServers || []).join(',');

    $.upstreamState.textContent = dirty ? '有未保存的修改' : '';
    $.upstreamWarn.hidden = !dirty;
    $.resetUpstreamBtn.disabled = !dirty;

    // 顶部导航上游菜单上同步未保存状态
    updateNavIndicators();
}

async function handleSaveUpstream(e) {
    e.preventDefault();

    const settings = collectUpstreamForm();

    if (settings.timeoutMilliseconds < 200 || settings.timeoutMilliseconds > 30000) {
        showToast('超时时间必须在 200–30000 毫秒之间', 'error');
        return;
    }

    $.saveUpstreamBtn.disabled = true;

    try {
        const response = await apiFetch('/api/upstream', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(settings)
        });

        if (!response.ok) {
            const err = await response.json().catch(() => ({}));
            throw new Error(err.error || `HTTP ${response.status}`);
        }

        const status = await response.json();
        savedUpstream = status;
        applyUpstreamToForm(status);

        const mode = settings.raceUpstreams ? '并行竞速' : '顺序尝试';
        showToast(`上游配置已保存并生效（${mode}）`, 'success');

        // 上游变更会清空缓存，刷新统计以反映
        loadCacheStats();
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('保存上游配置失败:', error);
            showToast(`保存失败: ${error.message}`, 'error');
        }
    } finally {
        $.saveUpstreamBtn.disabled = false;
    }
}

// --- 记录管理 -------------------------------------------------------------
async function loadRecords(silent = false) {
    if (!silent) {
        $.recordsBody.innerHTML = '<tr class="state-row"><td colspan="8"><span class="spinner"></span> 加载中…</td></tr>';
    }

    try {
        const response = await apiFetch(`${API_BASE}/records`);

        if (!response.ok) {
            throw new Error(`HTTP ${response.status}`);
        }

        const records = await response.json();
        allRecords = Array.isArray(records) ? records : [];

        $.recordCount.textContent = allRecords.length.toLocaleString();
        updateSourceFilterOptions();
        applySearchFilter();
        updateNavIndicators();

        if (!silent) {
            showToast(`成功加载 ${allRecords.length} 条记录`, 'success');
        }
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('加载记录失败:', error);
            $.recordsBody.innerHTML = `<tr class="state-row state-row--error"><td colspan="8">加载失败: ${escapeHtml(error.message)}</td></tr>`;
            showToast('加载记录失败', 'error');
        }
    }
}

function renderRecords(records) {
    if (records.length === 0) {
        $.recordsBody.innerHTML = `
            <tr class="state-row">
                <td colspan="8">
                    <div class="empty-state">
                        <svg><use href="#i-inbox"/></svg>
                        <strong>暂无记录</strong>
                        <span>从上方表单添加您的第一条 DNS 记录</span>
                    </div>
                </td>
            </tr>`;
        updateSelectionUi();
        return;
    }

    const html = records.map(rec => {
        // 泛域名前缀加高亮 span，便于在长列表中快速辨认
        const domainDisplay = rec.domain.startsWith('*.')
            ? `<span class="wild">*.</span>${escapeHtml(rec.domain.slice(2))}`
            : escapeHtml(rec.domain);

        const key = recordKey(rec);
        const selected = selectedRecordKeys.has(key);

        return `
            <tr data-domain="${escapeHtml(rec.domain)}" data-type="${escapeHtml(rec.type)}" data-value="${escapeHtml(rec.value)}"
                data-ttl="${escapeHtml(String(rec.ttl))}" data-weight="${escapeHtml(String(rec.weight ?? 1))}">
                <td class="col-select"><input type="checkbox" class="row-select" data-key="${escapeHtml(key)}" ${selected ? 'checked' : ''} aria-label="选择记录"></td>
                <td data-label="域名" class="rec-domain">${domainDisplay}</td>
                <td data-label="类型"><span class="tag tag--${escapeHtml(rec.type)}">${escapeHtml(rec.type)}</span></td>
                <td data-label="记录值" class="rec-value">
                    <div class="rec-value__text">${escapeHtml(rec.value)}</div>
                </td>
                <td data-label="来源">${escapeHtml(rec.source || '手动添加')}</td>
                <td data-label="权重" class="rec-weight num">${rec.type === 'A' || rec.type === 'AAAA' ? rec.weight ?? 1 : ''}</td>
                <td data-label="TTL" class="rec-ttl num">${rec.ttl.toLocaleString()}s</td>
                <td class="col-actions">
                    <div class="row-actions">
                        <button type="button" class="row-edit" title="编辑记录"
                                aria-label="编辑 ${escapeHtml(rec.domain)} ${escapeHtml(rec.type)} ${escapeHtml(rec.value)}">
                            <svg aria-hidden="true"><use href="#i-edit"/></svg>
                        </button>
                        <button type="button" class="row-del" title="删除记录"
                                aria-label="删除 ${escapeHtml(rec.domain)} ${escapeHtml(rec.type)} ${escapeHtml(rec.value)}">
                            <svg aria-hidden="true"><use href="#i-trash"/></svg>
                        </button>
                    </div>
                </td>
            </tr>`;
    }).join('');

    $.recordsBody.innerHTML = html;
    updateSelectionUi();
}

function handleRecordAction(event) {
    const control = event.target.closest('button, input.row-select');
    if (!control || !$.recordsBody.contains(control)) return;

    if (control.classList.contains('row-edit')) {
        handleEditRecord(control);
    } else if (control.classList.contains('row-del')) {
        handleDeleteRecord(control);
    } else if (control.classList.contains('row-select')) {
        handleRowSelect(control);
    }
}

function recordKey(record) {
    return JSON.stringify([record.domain, record.type, record.value]);
}

function recordKeyFromRow(row) {
    return recordKey({
        domain: row.dataset.domain,
        type: row.dataset.type,
        value: row.dataset.value
    });
}

function handleRowSelect(checkbox) {
    const row = checkbox.closest('tr');
    if (!row) return;

    const key = recordKeyFromRow(row);
    if (checkbox.checked) selectedRecordKeys.add(key);
    else selectedRecordKeys.delete(key);

    updateSelectionUi();
}

function handleSelectAllRecords() {
    const visible = [...$.recordsBody.querySelectorAll('.row-select')];

    if ($.selectAllRecords.checked) {
        visible.forEach(checkbox => {
            checkbox.checked = true;
            selectedRecordKeys.add(checkbox.dataset.key);
        });
    } else {
        visible.forEach(checkbox => {
            checkbox.checked = false;
            selectedRecordKeys.delete(checkbox.dataset.key);
        });
    }

    updateSelectionUi();
}

function updateSelectionUi() {
    const visible = [...$.recordsBody.querySelectorAll('.row-select')];
    const visibleSelected = visible.filter(checkbox => checkbox.checked).length;

    $.selectAllRecords.checked = visible.length > 0 && visibleSelected === visible.length;
    $.selectAllRecords.indeterminate = visibleSelected > 0 && visibleSelected < visible.length;
    $.batchDeleteBtn.hidden = visibleSelected === 0;
    $.batchDeleteBtn.querySelector('span').textContent = visibleSelected > 0
        ? `删除所选 (${visibleSelected})`
        : '删除所选';
}

async function handleBatchDelete() {
    const selected = [...selectedRecordKeys];
    if (selected.length === 0) return;

    if (!confirm(`确定要删除选中的 ${selected.length} 条记录吗？`)) return;

    try {
        for (const key of selected) {
            const [domain, type, value] = JSON.parse(key);
            const response = await apiFetch(
                `${API_BASE}/records/${encodeURIComponent(domain)}/${type}?value=${encodeURIComponent(value)}`,
                { method: 'DELETE' }
            );

            if (!response.ok) throw new Error(`HTTP ${response.status}`);
        }

        selectedRecordKeys.clear();
        showToast(`已删除 ${selected.length} 条记录`, 'success');
        await loadRecords(true);
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('批量删除记录失败:', error);
            showToast('批量删除失败', 'error');
        }
    }
}

function handleEditRecord(button) {
    const row = button.closest('tr');
    const record = {
        domain: row.dataset.domain,
        type: row.dataset.type,
        value: row.dataset.value,
        ttl: Number(row.dataset.ttl),
        weight: Number(row.dataset.weight)
    };

    editingRecord = record;
    $.domainInput.value = record.domain;
    $.typeSelect.value = record.type;
    $.valueInput.value = record.value;
    document.getElementById('ttl').value = record.ttl;
    $.weightInput.value = record.weight || 1;

    updateFormHints();
    setRecordFormMode('edit');
    $.domainInput.focus();
}

function setRecordFormMode(mode) {
    const editing = mode === 'edit';

    $.recordFormTitle.textContent = editing ? '编辑 DNS 记录' : '添加 DNS 记录';
    $.recordFormIcon.setAttribute('href', editing ? '#i-edit' : '#i-plus');
    $.recordSubmitIcon.setAttribute('href', editing ? '#i-check' : '#i-plus');
    $.recordSubmitText.textContent = editing ? '保存修改' : '添加记录';
    $.cancelEditBtn.hidden = !editing;
}

function resetRecordForm() {
    editingRecord = null;
    $.addRecordForm.reset();
    $.typeSelect.value = 'A';
    document.getElementById('ttl').value = '3600';
    $.weightInput.value = '1';
    updateFormHints();
    setRecordFormMode('add');
}

async function handleAddRecord(e) {
    e.preventDefault();

    const formData = new FormData(e.target);
    const record = {
        domain: formData.get('domain').trim(),
        type: formData.get('type'),
        value: formData.get('value').trim(),
        ttl: parseInt(formData.get('ttl'), 10),
        weight: parseInt(formData.get('weight'), 10) || 1
    };

    if (!record.domain || !record.value) {
        showToast('请填写所有必填字段', 'error');
        return;
    }

    if (isNaN(record.ttl) || record.ttl < 1) {
        showToast('TTL 必须为正整数', 'error');
        return;
    }

    if (!Number.isInteger(record.weight) || record.weight < 1 || record.weight > 1000) {
        showToast('权重必须是 1–1000 的整数', 'error');
        return;
    }

    try {
        const editing = editingRecord;
        const url = editing
            ? `${API_BASE}/records/${encodeURIComponent(editing.domain)}/${editing.type}?value=${encodeURIComponent(editing.value)}`
            : `${API_BASE}/records`;
        const method = editing ? 'PUT' : 'POST';

        const response = await apiFetch(url, {
            method,
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(record)
        });

        if (!response.ok) {
            const error = await response.json().catch(() => ({}));
            throw new Error(error.error || `HTTP ${response.status}`);
        }

        showToast(editing ? `已更新记录: ${record.domain}` : `已添加记录: ${record.domain}`, 'success');
        resetRecordForm();
        await loadRecords();
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            const action = editingRecord ? '更新' : '添加';
            console.error(`${action}记录失败:`, error);
            showToast(`${action}失败: ${error.message}`, 'error');
        }
    }
}

async function handleDeleteRecord(button) {
    const btn = button;
    const row = btn.closest('tr');
    const domain = row.dataset.domain;
    const type = row.dataset.type;
    const value = row.dataset.value;

    const recordLabel = `${domain} (${type})${value ? ` ${value}` : ''}`;
    if (!confirm(`确定要删除 ${recordLabel} 吗？`)) {
        return;
    }

    try {
        const query = value ? `?value=${encodeURIComponent(value)}` : '';
        const response = await apiFetch(
            `${API_BASE}/records/${encodeURIComponent(domain)}/${type}${query}`,
            { method: 'DELETE' }
        );

        if (!response.ok) {
            throw new Error(`HTTP ${response.status}`);
        }

        selectedRecordKeys.delete(recordKeyFromRow(row));
        showToast(`已删除记录: ${recordLabel}`, 'success');
        await loadRecords();
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('删除记录失败:', error);
            showToast('删除失败', 'error');
        }
    }
}

async function handleClearAll() {
    if (!confirm(`确定要清空所有 ${allRecords.length} 条记录吗？此操作不可恢复！`)) {
        return;
    }

    try {
        const response = await apiFetch(`${API_BASE}/records`, {
            method: 'DELETE'
        });

        if (!response.ok) {
            throw new Error(`HTTP ${response.status}`);
        }

        selectedRecordKeys.clear();
        showToast('已清空全部记录', 'success');
        await loadRecords();
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('清空记录失败:', error);
            showToast('清空失败', 'error');
        }
    }
}

// --- 搜索 -----------------------------------------------------------------
function handleSearch() {
    applySearchFilter();
}

function updateSourceFilterOptions() {
    const current = $.sourceFilter.value;
    const sources = [...new Set(allRecords.map(rec => rec.source || '手动添加'))].sort();

    $.sourceFilter.innerHTML = [
        '<option value="">全部来源</option>',
        ...sources.map(source => `<option value="${escapeHtml(source)}">${escapeHtml(source)}</option>`)
    ].join('');

    $.sourceFilter.value = sources.includes(current) ? current : '';
}

function applySearchFilter() {
    const rawQuery = $.searchInput.value.trim();
    const query = rawQuery.toLowerCase();
    const exact = $.exactSearch.checked;

    $.searchClear.hidden = !rawQuery;
    $.searchInput.placeholder = exact
        ? '输入完整域名、类型或记录值'
        : '搜索域名、类型或记录值';

    const sourceFilter = $.sourceFilter.value;

    if (!rawQuery && !sourceFilter) {
        renderRecords(allRecords);
        $.filterCount.textContent = '';
        return;
    }

    const filtered = allRecords.filter(rec => {
        const source = rec.source || '手动添加';
        if (sourceFilter && source !== sourceFilter) return false;

        if (!rawQuery) return true;

        const weight = String(rec.weight ?? 1);

        if (exact) {
            return rec.domain.toLowerCase() === query ||
                rec.type.toLowerCase() === query ||
                rec.value.toLowerCase() === query ||
                weight === rawQuery;
        }

        return rec.domain.toLowerCase().includes(query) ||
            rec.type.toLowerCase().includes(query) ||
            rec.value.toLowerCase().includes(query) ||
            weight.includes(query);
    });

    renderRecords(filtered);
    $.filterCount.textContent = `找到 ${filtered.length} / ${allRecords.length} 条`;
}

function clearSearch() {
    $.searchInput.value = '';
    applySearchFilter();
}

// --- 刷新 -----------------------------------------------------------------
async function handleRefresh() {
    $.refreshBtn.classList.add('is-busy');
    $.refreshBtn.disabled = true;

    try {
        await refreshActiveView();
        showToast('已刷新', 'info');
    } finally {
        $.refreshBtn.classList.remove('is-busy');
        $.refreshBtn.disabled = false;
    }
}

let autoRefreshTimer = 0;
let autoRefreshInFlight = false;

function startAutoRefresh() {
    scheduleAutoRefresh();
}

function scheduleAutoRefresh() {
    clearTimeout(autoRefreshTimer);
    autoRefreshTimer = setTimeout(runAutoRefresh, 30000);
}

async function runAutoRefresh() {
    if (autoRefreshInFlight) {
        scheduleAutoRefresh();
        return;
    }

    autoRefreshInFlight = true;
    try {
        const viewId = getActiveView();
        if (viewId === 'upstream' && !$.upstreamWarn.hidden) return;
        await loadViewData(viewId);
    } finally {
        autoRefreshInFlight = false;
        scheduleAutoRefresh();
    }
}

// --- 域名转发规则 ---------------------------------------------------------
async function loadForwardRules(silent = false) {
    if (!silent) {
        $.forwardRulesBody.innerHTML = '<tr class="state-row"><td colspan="5"><span class="spinner"></span> 加载中…</td></tr>';
    }

    try {
        const response = await apiFetch(FORWARD_RULES_API);
        if (!response.ok) {
            throw new Error(`HTTP ${response.status}`);
        }

        const data = await response.json();
        forwardRules = Array.isArray(data) ? data : [];
        $.forwardRuleCount.textContent = forwardRules.length.toLocaleString();
        renderForwardRules(forwardRules);
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('加载域名转发规则失败:', error);
            $.forwardRulesBody.innerHTML = `<tr class="state-row state-row--error"><td colspan="5">加载失败: ${escapeHtml(error.message)}</td></tr>`;
            if (!silent) showToast('加载域名转发规则失败', 'error');
        }
    }
}

function renderForwardRules(rules) {
    if (rules.length === 0) {
        $.forwardRulesBody.innerHTML = `
            <tr class="state-row">
                <td colspan="5">
                    <div class="empty-state">
                        <svg><use href="#i-globe"/></svg>
                        <strong>暂无域名转发规则</strong>
                        <span>为需要绕过本地泛域名、走公共 DNS 解析的子域名添加一条规则</span>
                    </div>
                </td>
            </tr>`;
        return;
    }

    $.forwardRulesBody.innerHTML = rules.map(rule => {
        const domainDisplay = rule.domain.startsWith('*.')
            ? `<span class="wild">*.</span>${escapeHtml(rule.domain.slice(2))}`
            : escapeHtml(rule.domain);

        const servers = Array.isArray(rule.upstreamDnsServers) ? rule.upstreamDnsServers : [];
        const upstreamHtml = servers.length === 0
            ? '<span class="fwd-badge fwd-badge--global">复用全局上游</span>'
            : `<div class="fwd-ip-list">${servers.map(ip => `<span class="fwd-ip-tag">${escapeHtml(ip)}</span>`).join('')}</div>`;

        const statusHtml = rule.enabled
            ? '<span class="fwd-status fwd-status--on">已启用</span>'
            : '<span class="fwd-status fwd-status--off">已停用</span>';

        const remarkHtml = rule.remark
            ? escapeHtml(rule.remark)
            : '<span class="text-subtle">—</span>';

        const toggleTitle = rule.enabled ? '停用规则' : '启用规则';
        const toggleIcon = rule.enabled ? 'pause' : 'play';

        return `
            <tr data-rule-id="${escapeHtml(rule.id)}" class="${rule.enabled ? '' : 'is-disabled-row'}">
                <td data-label="域名" class="domain-cell">${domainDisplay}</td>
                <td data-label="目标上游">${upstreamHtml}</td>
                <td data-label="状态">${statusHtml}</td>
                <td data-label="备注">${remarkHtml}</td>
                <td class="col-actions" data-label="操作">
                    <div class="row-actions">
                        <button type="button" class="btn btn--ghost btn--icon btn--sm fwd-toggle"
                                data-id="${escapeHtml(rule.id)}" data-enabled="${rule.enabled ? 'true' : 'false'}"
                                title="${toggleTitle}" aria-label="${toggleTitle} ${escapeHtml(rule.domain)}">
                            <svg aria-hidden="true"><use href="#i-${toggleIcon}"/></svg>
                        </button>
                        <button type="button" class="btn btn--ghost btn--icon btn--sm fwd-edit"
                                data-id="${escapeHtml(rule.id)}"
                                title="编辑规则" aria-label="编辑 ${escapeHtml(rule.domain)}">
                            <svg aria-hidden="true"><use href="#i-edit"/></svg>
                        </button>
                        <button type="button" class="btn btn--ghost btn--icon btn--sm row-del fwd-del"
                                data-id="${escapeHtml(rule.id)}" data-domain="${escapeHtml(rule.domain)}"
                                title="删除规则" aria-label="删除 ${escapeHtml(rule.domain)}">
                            <svg aria-hidden="true"><use href="#i-trash"/></svg>
                        </button>
                    </div>
                </td>
            </tr>`;
    }).join('');
}

function renderForwardServerChips() {
    $.forwardServerChips.innerHTML = forwardRuleServers.map(ip => {
        const safeIp = escapeHtml(ip);
        return `
            <span class="chip" role="listitem" data-ip="${safeIp}">
                <span class="chip__text">${safeIp}</span>
                <button type="button" class="chip__del" data-ip="${safeIp}" aria-label="移除 ${safeIp}">
                    <svg aria-hidden="true"><use href="#i-x"/></svg>
                </button>
            </span>`;
    }).join('');

    $.forwardServerChips.querySelectorAll('.chip__del').forEach(btn => {
        btn.addEventListener('click', () => removeForwardServer(btn.dataset.ip));
    });

    syncForwardQuickAddButtons();
}

function syncForwardQuickAddButtons() {
    document.querySelectorAll('.chip--forward-add').forEach(btn => {
        btn.disabled = forwardRuleServers.includes(btn.dataset.forwardIp);
    });
}

function addForwardServerFromInput() {
    const value = $.forwardServerInput.value.trim();
    if (!value) return;

    if (addForwardServer(value)) {
        $.forwardServerInput.value = '';
        $.forwardServerInput.setAttribute('aria-invalid', 'false');
    }
}

function addForwardServer(ip) {
    const value = (ip || '').trim();

    if (!isValidIp(value)) {
        showToast(`无效的 IP 地址: ${value}`, 'error');
        $.forwardServerInput.setAttribute('aria-invalid', 'true');
        return false;
    }

    if (forwardRuleServers.includes(value)) {
        showToast(`${value} 已在规则上游列表中`, 'info');
        return false;
    }

    if (isLoopback(value)) {
        showToast('不能将上游指向本机地址，会形成查询环路', 'error');
        return false;
    }

    if (forwardRuleServers.length >= 16) {
        showToast('单条规则最多配置 16 个上游服务器', 'error');
        return false;
    }

    forwardRuleServers.push(value);
    renderForwardServerChips();
    return true;
}

function removeForwardServer(ip) {
    forwardRuleServers = forwardRuleServers.filter(s => s !== ip);
    renderForwardServerChips();
}

function resetForwardRuleForm() {
    editingForwardRuleId = null;
    forwardRuleServers = [];
    $.forwardRuleForm.reset();
    $.forwardServerInput.value = '';
    $.forwardServerInput.setAttribute('aria-invalid', 'false');
    $.forwardFormTitle.textContent = '域名转发规则';
    $.forwardFormIcon.setAttribute('href', '#i-globe');
    $.forwardSubmitText.textContent = '添加规则';
    $.forwardSubmitIcon.setAttribute('href', '#i-plus');
    $.cancelForwardEditBtn.hidden = true;
    renderForwardServerChips();
}

function startEditForwardRule(rule) {
    editingForwardRuleId = rule.id;
    $.forwardDomain.value = rule.domain;
    $.forwardRemark.value = rule.remark || '';
    forwardRuleServers = Array.isArray(rule.upstreamDnsServers) ? [...rule.upstreamDnsServers] : [];
    $.forwardServerInput.value = '';
    $.forwardFormTitle.textContent = `编辑转发规则：${rule.domain}`;
    $.forwardFormIcon.setAttribute('href', '#i-edit');
    $.forwardSubmitText.textContent = '保存修改';
    $.forwardSubmitIcon.setAttribute('href', '#i-check');
    $.cancelForwardEditBtn.hidden = false;
    renderForwardServerChips();
    $.forwardDomain.focus();
}

async function handleSaveForwardRule(e) {
    e.preventDefault();

    // 若用户在输入框填了 IP 还没按回车，自动吸收进来
    const pendingIp = $.forwardServerInput.value.trim();
    if (pendingIp && !addForwardServer(pendingIp)) {
        return;
    }
    if (pendingIp) {
        $.forwardServerInput.value = '';
    }

    const domain = $.forwardDomain.value.trim();
    if (!domain) {
        showToast('请输入域名', 'error');
        $.forwardDomain.focus();
        return;
    }

    const existingRule = editingForwardRuleId
        ? forwardRules.find(r => r.id === editingForwardRuleId)
        : null;

    const payload = {
        domain,
        upstreamDnsServers: [...forwardRuleServers],
        enabled: existingRule ? existingRule.enabled : true,
        remark: $.forwardRemark.value.trim() || null
    };

    $.forwardSubmitBtn.disabled = true;
    try {
        const isEdit = !!editingForwardRuleId;
        const url = isEdit
            ? `${FORWARD_RULES_API}/${encodeURIComponent(editingForwardRuleId)}`
            : FORWARD_RULES_API;
        const response = await apiFetch(url, {
            method: isEdit ? 'PUT' : 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });

        if (!response.ok) {
            const err = await response.json().catch(() => ({}));
            throw new Error(err.error || `HTTP ${response.status}`);
        }

        resetForwardRuleForm();
        await loadForwardRules(true);
        loadCacheStats();
        showToast(isEdit ? '转发规则已更新并生效' : '转发规则已添加并生效', 'success');
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('保存域名转发规则失败:', error);
            showToast(`保存失败: ${error.message}`, 'error');
        }
    } finally {
        $.forwardSubmitBtn.disabled = false;
    }
}

async function handleForwardRuleAction(e) {
    const toggleBtn = e.target.closest('.fwd-toggle');
    if (toggleBtn) {
        if (toggleBtn.disabled) return;
        const id = toggleBtn.dataset.id;
        const nextEnabled = toggleBtn.dataset.enabled !== 'true';
        await toggleForwardRule(id, nextEnabled, toggleBtn);
        return;
    }

    const editBtn = e.target.closest('.fwd-edit');
    if (editBtn) {
        const rule = forwardRules.find(r => r.id === editBtn.dataset.id);
        if (rule) startEditForwardRule(rule);
        return;
    }

    const delBtn = e.target.closest('.fwd-del');
    if (delBtn) {
        if (delBtn.disabled) return;
        await deleteForwardRule(delBtn.dataset.id, delBtn.dataset.domain, delBtn);
    }
}

async function toggleForwardRule(id, enabled, button) {
    if (button) button.disabled = true;
    try {
        const response = await apiFetch(`${FORWARD_RULES_API}/${encodeURIComponent(id)}`, {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ enabled })
        });

        if (!response.ok) {
            const err = await response.json().catch(() => ({}));
            throw new Error(err.error || `HTTP ${response.status}`);
        }

        await loadForwardRules(true);
        loadCacheStats();
        showToast(enabled ? '转发规则已启用' : '转发规则已停用', 'success');
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('切换转发规则状态失败:', error);
            showToast(`操作失败: ${error.message}`, 'error');
        }
    } finally {
        if (button) button.disabled = false;
    }
}

async function deleteForwardRule(id, domain, button) {
    if (!confirm(`确定删除域名转发规则 "${domain}" 吗？\n删除后将恢复按本地记录与默认上游解析。`)) {
        return;
    }

    if (button) button.disabled = true;
    try {
        const response = await apiFetch(`${FORWARD_RULES_API}/${encodeURIComponent(id)}`, {
            method: 'DELETE'
        });

        if (!response.ok) {
            const err = await response.json().catch(() => ({}));
            throw new Error(err.error || `HTTP ${response.status}`);
        }

        if (editingForwardRuleId === id) {
            resetForwardRuleForm();
        }

        await loadForwardRules(true);
        loadCacheStats();
        showToast(`已删除转发规则: ${domain}`, 'success');
    } catch (error) {
        if (error.message !== 'Unauthorized') {
            console.error('删除转发规则失败:', error);
            showToast(`删除失败: ${error.message}`, 'error');
        }
    } finally {
        if (button) button.disabled = false;
    }
}

// --- Toast 提示 -----------------------------------------------------------
// 改为创建/移除元素，而非复用：连续操作时提示可堆叠显示
function showToast(message, type = 'info') {
    const toast = document.createElement('div');
    toast.className = `toast toast--${type}`;

    const iconMap = {
        success: 'check',
        error: 'alert',
        info: 'info'
    };

    toast.innerHTML = `
        <svg aria-hidden="true"><use href="#i-${iconMap[type] || 'info'}"/></svg>
        <span>${escapeHtml(message)}</span>
    `;

    $.toastHost.appendChild(toast);

    // 强制 reflow 触发进入动画
    toast.offsetHeight;

    setTimeout(() => {
        toast.classList.add('is-leaving');
        setTimeout(() => toast.remove(), 200);
    }, 3500);
}

// --- 工具 -----------------------------------------------------------------
/// HTML 转义。同时用于元素内容与属性值，因此必须转义引号：
/// 基于 textContent 的写法不会转义 " 和 '，属性值里含双引号的域名
/// 可以闭合属性并注入 onfocus/autofocus 等，构成可利用的 XSS。
function escapeHtml(str) {
    return String(str ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

