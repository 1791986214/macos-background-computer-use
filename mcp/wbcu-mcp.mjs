#!/usr/bin/env node
/**
 * wbcu-mcp — WorkBuddy macOS Computer Use MCP 服务器
 *
 * 把 wbcu 原生辅助进程包装成 MCP 工具，供 WorkBuddy Agent 调用。
 * 零依赖：手写 JSON-RPC 2.0 over stdio（Content-Length 帧不需要，MCP stdio 用换行分隔 JSON）。
 */
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, readdirSync, rmSync } from 'node:fs';
import path from 'node:path';
import os from 'node:os';

const WBCU = process.env.WBCU_BIN || path.join(os.homedir(), '.local/bin/wbcu');
const SERVER_INFO = { name: 'wbcu-computer-use', version: '0.6.8' };
const PROTOCOL = '2025-06-18';

// ---------- 会话（持续捕获）状态 ----------
const streams = new Map(); // app -> stream child
const ownedIds = new Set(); // Includes ended IDs so late requests cannot change scope.
const pending = new Map();
const sessionActions = ['start', 'list', 'state', 'capture', 'inspect', 'click', 'type', 'key', 'cursor', 'verify', 'end'];
const ghostActions = ['start', 'move', 'click', 'hide', 'stop', 'status'];
const expectationMatches = ['equals', 'contains', 'not_equals', 'changed', 'not_changed'];
let commandQueue = Promise.resolve();
const CLI_OUTPUT_LIMIT = 64 * 1024 * 1024;
let instanceDir;

function instancePath(name) {
  // Darwin's Unix socket path limit rules out a long TMPDIR.
  instanceDir ??= mkdtempSync('/tmp/wbcu-mcp-');
  return path.join(instanceDir, name);
}

function nativeEnv(scope) {
  return {
    ...process.env,
    ...(scope === 'owned' ? { WBCU_SESSION_DIR: instancePath('sessions') } : {}),
    WBCU_GHOST_DIR: instancePath(scope),
  };
}

function runWbcu(args, { timeoutMs = 30000, signal, env } = {}) {
  if (signal?.aborted) return Promise.resolve({ code: null, out: '', err: '请求已取消', json: null });
  return new Promise((resolve) => {
    const proc = spawn(WBCU, args, { stdio: ['ignore', 'pipe', 'pipe'], env });
    const output = [];
    const diagnostics = [];
    let bytes = 0;
    let error;
    const interrupt = (reason) => {
      error ??= reason;
      proc.kill('SIGKILL');
    };
    const abort = () => interrupt('请求已取消，动作可能已投递');
    const timer = setTimeout(() => interrupt('wbcu 超时，动作可能已投递'), timeoutMs);
    signal?.addEventListener('abort', abort, { once: true });
    const collect = (chunks, chunk) => {
      bytes += chunk.length;
      if (bytes > CLI_OUTPUT_LIMIT) return interrupt('wbcu 输出超出 64 MiB');
      chunks.push(chunk);
    };
    proc.stdout.on('data', (chunk) => collect(output, chunk));
    proc.stderr.on('data', (chunk) => collect(diagnostics, chunk));
    proc.once('error', (cause) => { error ??= cause.message; });
    proc.once('close', (code, exitSignal) => {
      clearTimeout(timer);
      signal?.removeEventListener('abort', abort);
      const out = Buffer.concat(output).toString('utf8').trim();
      const err = error || Buffer.concat(diagnostics).toString('utf8').trim() || exitSignal || '';
      let json = null;
      try { json = JSON.parse(out); } catch { /* Keep the CLI diagnostics. */ }
      resolve({ code: error ? null : code, out, err, json });
    });
  });
}

function option(key, value) {
  // Swift Args accepts --key=value, including text beginning with "--".
  return `--${key}=${value}`;
}

function validWindow(value) {
  return Number.isInteger(value) && value > 0 && value <= 0xffffffff;
}

function validId(value) {
  return typeof value === 'string' && /^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$/.test(value);
}

function resolveApp(arg) {
  // 允许传 bundle id / 名称 / pid
  return String(arg ?? '').trim();
}

// ---------- 工具定义 ----------
const TOOLS = [
  {
    name: 'cu_session',
    description:
      '【推荐入口】建立一次性会话并在其中完成整套后台操作：start → capture/inspect → click/type/key → verify → end。' +
      '每个任务调用一次 start，后续始终传入返回的 session_id；动作走 AX 语义或进程级定向投递，' +
      '不移动真实鼠标、不切换前台、不抢键盘焦点。任务结束务必 end 释放资源。',
    inputSchema: {
      type: 'object',
      properties: {
        action: {
          type: 'string',
          enum: sessionActions,
          description: 'start=建会话；capture=抓窗口画面；inspect=读 AX 树；click/type/key=执行操作；verify=断言结果；end=释放',
        },
        session_id: { type: 'string', description: 'start 返回的会话 id，后续动作必填' },
        app: { type: 'string', description: 'start 时指定：bundleId / 应用名 / pid' },
        window_id: { type: 'integer', description: 'start 时绑定指定窗口' },
        identifier: { type: 'string', description: 'click 时匹配 AXIdentifier' },
        element_index: { type: 'number', description: 'inspect 返回的 index，用于按元素操作' },
        text: { type: 'string', description: 'click 时按文本匹配元素；type 时要输入的内容' },
        key: { type: 'string', description: '如 "cmd+a"、"Return"' },
        x: { type: 'number', description: 'click 用屏幕坐标，cursor 用窗口局部坐标' },
        y: { type: 'number', description: 'click 用屏幕坐标，cursor 用窗口局部坐标' },
        expect: { type: 'string', description: 'click 的语义后置条件，或 verify 时在 AX 文本中查找的值' },
        expect_el: { type: 'string', description: 'click 时用于验证的 AX 选择器，如 role:AXStaticText' },
        match: { type: 'string', enum: expectationMatches, description: 'click 期望值的匹配方式' },
        idempotent: { type: 'boolean', description: 'click 前条件已满足时允许跳过点击' },
        expect_timeout: { type: 'integer', description: 'click 的验证等待毫秒数' },
        out_path: { type: 'string', description: 'capture：截图保存路径' },
        max_nodes: { type: 'number', description: 'inspect 最大节点数，默认 200' },
        depth: { type: 'integer', description: 'inspect 最大深度' },
        max_width: { type: 'integer', description: 'capture 截图最大宽度' },
        animate: { type: 'boolean', description: 'cursor 移动时使用动画' },
        label: { type: 'string', description: '动作标签，显示在虚拟光标旁' },
        exact: { type: 'boolean', description: 'click 按文本匹配时要求完全相等，避免 "9" 撞 "99"' },
        no_ghost: { type: 'boolean', description: '不显示虚拟光标（不影响操作本身）' },
        no_verify: { type: 'boolean', description: '跳过结果验证（不建议）' },
      },
      required: ['action'],
    },
  },
  {
    name: 'cu_permissions',
    description: '检查 macOS 三态权限：辅助功能(Accessibility)、屏幕录制(Screen Recording)、输入注入(PostEvent)。返回授权归属 App。',
    inputSchema: { type: 'object', properties: { prompt: { type: 'boolean', description: '是否触发系统授权弹窗' } } },
  },
  {
    name: 'cu_list_apps',
    description: '列出当前运行中的 macOS 应用（含 pid、bundleId、窗口数、是否前台）。',
    inputSchema: { type: 'object', properties: { include_background: { type: 'boolean' } } },
  },
  {
    name: 'cu_list_windows',
    description: '列出应用窗口（windowId、标题、位置尺寸）。默认只列前台可见窗口；已自动排除窗口共享指示器那类系统胶囊窗。',
    inputSchema: {
      type: 'object',
      properties: { app: { type: 'string' }, all: { type: 'boolean' } },
      required: ['app'],
    },
  },
  {
    name: 'cu_get_app_state',
    description: '获取指定应用的当前状态：Accessibility UI 元素树文本 + 一张窗口截图。这是每次操作前后都应该调用的观察入口。',
    inputSchema: {
      type: 'object',
      properties: {
        app: { type: 'string', description: '应用名 / bundle id / pid' },
        max_nodes: { type: 'number', description: '元素树最多返回多少个节点，默认 300' },
        max_width: { type: 'number', description: '截图最大宽度，默认 1024' },
        with_image: { type: 'boolean', description: '是否返回截图图像内容，默认 true' },
      },
      required: ['app'],
    },
  },
  {
    name: 'cu_click',
    description: '点击指定的应用或窗口。可用 element_index 或屏幕坐标 x,y。AXPress 只用于左键单击。',
    inputSchema: {
      type: 'object',
      properties: {
        app: { type: 'string' },
        element_index: { type: 'number' },
        x: { type: 'number' },
        y: { type: 'number' },
        button: { type: 'string', enum: ['left', 'right', 'middle'] },
        count: { type: 'number', description: '1=单击 2=双击' },
        window_id: { type: 'number', description: '目标窗口 ID，坐标点击时建议显式给出' },
        mode: {
          type: 'string',
          enum: ['auto', 'ax', 'targeted', 'global'],
          description: 'auto=左键单击优先 AXPress，否则定向投递；targeted=只走 postToPid+窗口上下文；global=前台真实鼠标注入',
        },
        allow_global: { type: 'boolean', description: '明确授权 mode=global 使用前台真实指针' },
        verify: { type: 'boolean', description: '点击后对比 AX 树指纹确认 UI 真的变了，默认 true' },
        ghost: { type: 'boolean', description: '显示 Agent 虚拟光标（不碰真实鼠标）' },
      },
      anyOf: [{ required: ['app'] }, { required: ['window_id'] }],
    },
  },
  {
    name: 'cu_find_elements',
    description: '按文本/角色/动作在应用 UI 树里查找元素，返回 element_index 与位置。',
    inputSchema: {
      type: 'object',
      properties: { app: { type: 'string' }, text: { type: 'string' }, role: { type: 'string' }, action: { type: 'string' } },
      required: ['app'],
    },
  },
  {
    name: 'cu_set_value',
    description: '直接设置输入框/文本元素的 AXValue（比模拟键入更可靠，支持中文）。',
    inputSchema: {
      type: 'object',
      properties: { app: { type: 'string' }, element_index: { type: 'number' }, value: { type: 'string' } },
      required: ['app', 'element_index', 'value'],
    },
  },
  {
    name: 'cu_type_text',
    description: '向指定应用键入文本（Unicode 事件，支持中文与 emoji）。目标应用不需要在前台。',
    inputSchema: {
      type: 'object',
      properties: { app: { type: 'string' }, text: { type: 'string' } },
      required: ['app', 'text'],
    },
  },
  {
    name: 'cu_press_key',
    description: '按键/快捷键，如 "Return"、"cmd+shift+g"、"super+c"。按键只发给目标应用，不会触发全局快捷键。',
    inputSchema: {
      type: 'object',
      properties: { app: { type: 'string' }, key: { type: 'string' }, repeat: { type: 'number' } },
      required: ['app', 'key'],
    },
  },
  {
    name: 'cu_scroll',
    description: '在指定位置滚动页面。',
    inputSchema: {
      type: 'object',
      properties: { app: { type: 'string' }, direction: { type: 'string', enum: ['up', 'down', 'left', 'right'] }, pages: { type: 'number' }, x: { type: 'number' }, y: { type: 'number' } },
      required: ['app', 'direction'],
    },
  },
  {
    name: 'cu_perform_action',
    description: '对元素执行 AX 动作（如 AXPress、AXShowMenu、AXConfirm）。只在元素确实暴露了该动作时可用。',
    inputSchema: {
      type: 'object',
      properties: { app: { type: 'string' }, element_index: { type: 'number' }, action: { type: 'string' } },
      required: ['app', 'element_index', 'action'],
    },
  },
  {
    name: 'cu_start_capture',
    description: '开始对指定应用窗口做「窗口级持续捕获」（SCStream）。注意：这会让 macOS 在该窗口左上角显示系统级紫色共享指示器（这是系统的隐私提示，不是 UI 装饰）。',
    inputSchema: {
      type: 'object',
      properties: { app: { type: 'string' }, seconds: { type: 'number', description: '持续秒数，默认 600' }, frames_dir: { type: 'string' } },
      required: ['app'],
    },
  },
  {
    name: 'cu_stop_capture',
    description: '停止持续捕获并释放资源（系统紫色指示器随之消失）。',
    inputSchema: { type: 'object', properties: { app: { type: 'string' } } },
  },
  {
    name: 'cu_ghost',
    description: 'Agent 虚拟光标：在屏幕上显示一个独立于系统鼠标的紫色指针，用于展示 Agent 的操作位置。只是可视化，不投递输入、不移动真实鼠标、不抢焦点。',
    inputSchema: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ghostActions },
        x: { type: 'number' },
        y: { type: 'number' },
        label: { type: 'string', description: '点击时显示的动作标签，如 "click"、"drag"' },
      },
      required: ['action'],
    },
  },
  {
    name: 'cu_indicator_status',
    description: '探测目标窗口当前是否处于被共享/捕获状态：读取 AX 树里的 WindowSharingSessionButton 与标题栏紫色像素。用于验证捕获是否真的生效、是否已停止。',
    inputSchema: { type: 'object', properties: { app: { type: 'string' } }, required: ['app'] },
  },
];

// ---------- 工具实现 ----------
function toolResult(text, extra = []) {
  return { content: [{ type: 'text', text }, ...extra] };
}

function toolError(text) {
  return { ...toolResult(text), isError: true };
}

function cliFailed(result) {
  return result.code !== 0 || result.json?.ok === false
    || ['failure', 'inconclusive'].includes(result.json?.result)
    || (typeof result.json?.error === 'string' && result.json.error.length > 0);
}

function cliResult(result) {
  const text = result.out || result.err || `wbcu exit: ${result.code}`;
  if (cliFailed(result)) return toolError(text);
  if (result.json === null) return toolError(`wbcu did not return JSON: ${text}`);
  return toolResult(text);
}

async function callSession(args, signal) {
  const act = args.action ?? 'list';
  if (!sessionActions.includes(act)) return toolError('不支持的会话动作');
  const sid = args.session_id;
  const argv = ['session', act, '--json'];
  let scope = 'owned';
  if (act === 'start') {
    const app = resolveApp(args.app);
    if (!app) return toolError('start 需要 app 参数');
    argv.push('--new', option('app', app));
    if (args.window_id !== undefined) {
      if (!validWindow(args.window_id)) return toolError('window_id 需要有效的窗口号');
      argv.push(option('window', args.window_id));
    }
    if (args.no_ghost) argv.push('--no-ghost');
  } else if (act !== 'list') {
    if (!validId(sid)) return toolError(`${act} 需要有效的 session_id`);
    if (!ownedIds.has(sid)) {
      // Explicit end of a caller-supplied ID remains compatible. The caller
      // selects exactly one session. Automatic cleanup is always private.
      scope = act === 'end' ? null : 'external';
    }
    argv.push(option('id', sid));
  }

  switch (act) {
    case 'capture':
      if (args.out_path) argv.push(option('out', args.out_path));
      if (args.max_width !== undefined) argv.push(option('max-width', args.max_width));
      break;
    case 'inspect': {
      const max = args.max_nodes ?? 200;
      if (!Number.isSafeInteger(max) || max < 1) return toolError('max_nodes 需要正整数');
      argv.push(option('max', max));
      if (args.depth !== undefined) argv.push(option('depth', args.depth));
      break;
    }
    case 'click': {
      if (args.element_index !== undefined) {
        if (!Number.isSafeInteger(args.element_index) || args.element_index < 0) return toolError('element_index 需要非负整数');
        argv.push(option('element', args.element_index));
      } else if (args.identifier) {
        argv.push(option('identifier', args.identifier));
      } else if (args.text) {
        argv.push(option('text', args.text));
      } else if (Number.isFinite(args.x) && Number.isFinite(args.y)) {
        argv.push(option('x', args.x), option('y', args.y));
      } else {
        return toolError('click 需要 element_index / identifier / text / x+y 之一');
      }
      if (args.exact) argv.push('--exact');
      if (args.label) argv.push(option('label', args.label));
      if (args.no_ghost) argv.push('--no-ghost');
      if (args.no_verify && args.expect === undefined) argv.push('--no-verify');
      if (args.expect !== undefined) {
        if (typeof args.expect !== 'string' || args.expect === '') return toolError('expect 需要非空字符串');
        argv.push(option('expect', args.expect));
        if (args.expect_el) argv.push(option('expect-el', args.expect_el));
        if (args.match !== undefined) {
          if (!expectationMatches.includes(args.match)) return toolError('不支持的验证匹配方式');
          argv.push(option('match', args.match));
        }
        if (args.idempotent) argv.push('--idempotent');
        if (args.expect_timeout !== undefined) {
          if (!Number.isSafeInteger(args.expect_timeout) || args.expect_timeout < 1 || args.expect_timeout >= 60000) {
            return toolError('expect_timeout 需要小于命令超时 60000 毫秒的正整数');
          }
          argv.push(option('expect-timeout', args.expect_timeout));
        }
      } else if (args.expect_el || args.match || args.idempotent || args.expect_timeout !== undefined) {
        return toolError('验证选项需要同时提供 expect');
      }
      break;
    }
    case 'type':
      if (typeof args.text !== 'string') return toolError('type 需要 text');
      argv.push(option('text', args.text));
      if (args.element_index !== undefined) {
        if (!Number.isSafeInteger(args.element_index) || args.element_index < 0) return toolError('element_index 需要非负整数');
        argv.push(option('element', args.element_index));
      }
      break;
    case 'key':
      if (!args.key) return toolError('key 需要 key');
      argv.push(option('combo', args.key));
      break;
    case 'cursor':
      if (!Number.isFinite(args.x) || !Number.isFinite(args.y)) return toolError('cursor 需要 x/y');
      argv.push(option('x', args.x), option('y', args.y));
      if (args.label) argv.push(option('label', args.label));
      if (args.animate) argv.push('--animate');
      break;
    case 'verify':
      if (args.expect !== undefined) {
        if (typeof args.expect !== 'string' || args.expect === '') return toolError('expect 需要非空字符串');
        argv.push(option('expect', args.expect));
      }
      break;
  }

  const env = scope ? nativeEnv(scope) : undefined;
  const result = await runWbcu(argv, { timeoutMs: 60000, signal, env });
  if (act === 'start') {
    const id = result.json?.session?.id;
    if (!signal.aborted && !cliFailed(result) && validId(id) && result.json.reused === false
        && !ownedIds.has(id)) {
      ownedIds.add(id);
    } else {
      // Native start persists before printing the ID. A killed or failed child may leave
      // an unannounced session, which cannot be used by any later request.
      if (existsSync(env.WBCU_SESSION_DIR)) {
        for (const entry of readdirSync(env.WBCU_SESSION_DIR)) {
          if (entry.endsWith('.json') && !ownedIds.has(entry.slice(0, -5))) {
            rmSync(path.join(env.WBCU_SESSION_DIR, entry), { force: true });
          }
        }
      }
      if (!cliFailed(result)) return toolError('未能确认创建了新会话');
    }
  }
  if (act === 'key' && result.json?.verification === 'no_observable_change') return toolError(result.out);
  return cliResult(result);
}

async function callTool(name, args, signal) {
  const app = resolveApp(args.app);
  const needsApp = ['cu_list_windows', 'cu_get_app_state', 'cu_find_elements', 'cu_set_value',
    'cu_type_text', 'cu_press_key', 'cu_scroll', 'cu_perform_action', 'cu_start_capture', 'cu_indicator_status'];
  if (!app && needsApp.includes(name)) return toolError('需要 app 参数');
  const run = (argv, options = {}) => runWbcu(argv, { ...options, signal });

  switch (name) {
    case 'cu_session':
      return callSession(args, signal);

    case 'cu_permissions': {
      const r = await run(['perm', '--json', ...(args.prompt ? ['--prompt'] : [])], { timeoutMs: 60000 });
      return cliResult(r);
    }

    case 'cu_list_apps': {
      const r = await run(['apps', '--json', ...(args.include_background ? ['--all'] : [])]);
      return cliResult(r);
    }

    case 'cu_list_windows': {
      const r = await run(['windows', '--json', option('app', app), ...(args.all ? ['--all'] : [])]);
      return cliResult(r);
    }

    case 'cu_get_app_state': {
      const maxNodes = String(args.max_nodes ?? 300);
      const r = await run(['app-state', '--json', option('app', app), '--max', maxNodes,
        '--max-width', String(args.max_width ?? 1024)], { timeoutMs: 60000 });
      if (cliFailed(r) || !r.json) return cliResult(r);
      const axText = r.json.axText || '';
      const shot = r.json.screenshot;
      const meta = {
        app: r.json.app, pid: r.json.pid, windowId: r.json.windowId,
        nodeCount: r.json.nodeCount, screenshot: shot,
      };
      const extra = [];
      if (args.with_image !== false && shot && existsSync(shot)) {
        const buf = readFileSync(shot);
        // 控制体积：>3MB 的图不回传
        if (buf.length < 3 * 1024 * 1024) {
          extra.push({ type: 'image', data: buf.toString('base64'), mimeType: 'image/png' });
        }
      }
      return toolResult(`${JSON.stringify(meta)}\n\n${axText}`, extra);
    }

    case 'cu_find_elements': {
      const argv = ['ax-find', '--json', option('app', app)];
      if (args.text) argv.push(option('text', args.text));
      if (args.role) argv.push(option('role', args.role));
      if (args.action) argv.push(option('action', args.action));
      const r = await run(argv);
      return cliResult(r);
    }

    case 'cu_click': {
      const mode = args.mode ?? 'auto';
      if (!['auto', 'ax', 'targeted', 'global'].includes(mode)) return toolError('无效的点击模式');
      if (mode === 'global' && args.allow_global !== true) return toolError('前台点击需要 allow_global=true');
      const button = args.button ?? 'left';
      const count = args.count ?? 1;
      const hasWindow = args.window_id !== undefined;
      if (hasWindow && !validWindow(args.window_id)) {
        return toolError('window_id 需要有效的窗口号');
      }
      const target = [];
      if (app) target.push(option('app', app));
      if (hasWindow) target.push(option('window', String(args.window_id)));
      if (!target.length) return toolError('需要 app 或 window_id');

      if (!Number.isSafeInteger(count) || count < 1) return toolError('count 需要正整数');
      const extra = [option('mode', mode), option('button', button), option('count', count), '--json'];
      if (mode === 'global') extra.push('--allow-global');
      if (args.verify !== false) extra.push('--verify');
      if (args.ghost || process.env.WBCU_GHOST === '1') extra.push('--ghost');

      let { x, y } = args;
      if (args.element_index !== undefined) {
        if (!app || !Number.isSafeInteger(args.element_index) || args.element_index < 0) {
          return toolError('element_index 需要 app 参数和非负整数索引');
        }
        const tree = await run(['ax-tree', '--json', option('app', app), '--max', '4000']);
        if (cliFailed(tree) || !tree.json) return cliResult(tree);
        const item = tree.json?.items?.find((i) => i.index === args.element_index);
        if (!item || ![item.x, item.y, item.w, item.h].every(Number.isFinite)
            || item.w <= 0 || item.h <= 0) {
          if (item && !hasWindow && button === 'left' && count === 1 && args.verify === false
              && (mode === 'auto' || mode === 'ax')) {
            return cliResult(await run(['ax-act', option('app', app), option('index', String(args.element_index)), '--json']));
          }
          return toolError('目标元素没有可用坐标');
        }
        x = item.x + item.w / 2;
        y = item.y + item.h / 2;
      }
      if (!Number.isFinite(x) || !Number.isFinite(y)) return toolError('需要 element_index 或 x/y');
      return cliResult(await run(['click', ...target, '--x', String(x), '--y', String(y), ...extra], { env: nativeEnv('manual') }));
    }

    case 'cu_ghost': {
      const sub = args.action ?? 'status';
      if (!ghostActions.includes(sub)) return toolError('不支持的虚拟光标动作');
      const argv = ['ghost', sub];
      if (sub === 'move') {
        if (!Number.isFinite(args.x) || !Number.isFinite(args.y)) return toolError('虚拟光标移动需要 x 和 y');
        argv.push(option('x', args.x), option('y', args.y));
      }
      if (args.label) argv.push(option('label', args.label));
      argv.push('--json');
      const r = await run(argv, { env: nativeEnv('manual') });
      return cliResult(r);
    }

    case 'cu_set_value': {
      const r = await run(['ax-set', option('app', app), option('index', String(args.element_index)), option('value', String(args.value ?? '')), '--json']);
      return cliResult(r);
    }

    case 'cu_type_text': {
      const r = await run(['type', option('app', app), option('text', String(args.text ?? '')), '--json']);
      return cliResult(r);
    }

    case 'cu_press_key': {
      const r = await run(['key', option('app', app), option('combo', String(args.key)), option('repeat', String(args.repeat ?? 1)), '--json']);
      return cliResult(r);
    }

    case 'cu_scroll': {
      const dir = String(args.direction || 'down').toLowerCase();
      const pages = args.pages ?? 1;
      const dx = dir === 'left' ? -5 * pages : dir === 'right' ? 5 * pages : 0;
      const dy = dir === 'up' ? 5 * pages : dir === 'down' ? -5 * pages : 0;
      const argv = ['scroll', option('app', app), '--dx', String(dx), '--dy', String(dy), '--json'];
      if (args.x !== undefined || args.y !== undefined) {
        if (!Number.isFinite(args.x) || !Number.isFinite(args.y)) return toolError('滚动坐标需要 x 和 y');
        argv.push(option('x', args.x), option('y', args.y));
      }
      const r = await run(argv);
      return cliResult(r);
    }

    case 'cu_perform_action': {
      const r = await run(['ax-act', option('app', app), option('index', String(args.element_index)), option('action', String(args.action)), '--json']);
      return cliResult(r);
    }

    case 'cu_start_capture': {
      if (!app) return toolError('需要 app');
      if (closing) return toolError('MCP 正在关闭');
      if (streams.has(app)) return toolError(`应用 ${app} 已在捕获中`);
      const seconds = args.seconds ?? 600;
      if (!Number.isFinite(seconds) || seconds <= 0 || seconds > Number.MAX_SAFE_INTEGER / 1e9) return toolError('seconds 超出有效范围');
      const argv = ['stream', option('app', app), '--seconds', String(seconds), '--json'];
      if (args.frames_dir) argv.push(option('dir', String(args.frames_dir)));
      const session = startStream(app, argv);
      const result = await waitForStream(session, 1500, signal);
      if (signal.aborted) {
        await stopStream(session);
        return toolError('捕获已取消');
      }
      if (result) {
        return cliResult({ ...result, out: result.out || '持续捕获进程已退出' });
      }
      return toolResult(`已启动捕获进程（${seconds}s），窗口帧尚未确认`);
    }

    case 'cu_stop_capture': {
      const current = app ? [streams.get(app)].filter(Boolean) : [...streams.values()];
      if (!current.length) return toolResult('当前没有进行中的捕获会话');
      const results = await Promise.all(current.map(stopStream));
      const apps = current.map((session) => session.app).join(', ');
      if (results.some((result) => !result)) return toolError(`尚未确认停止捕获：${apps}`);
      return toolResult(`已停止捕获：${apps}`);
    }

    case 'cu_indicator_status': {
      const r = await run(['indicator-scan', '--json', option('app', app)]);
      return cliResult(r);
    }

    default:
      throw new Error(`unknown tool: ${name}`);
  }
}

function startStream(app, argv) {
  const proc = spawn(WBCU, argv, { stdio: ['ignore', 'pipe', 'pipe'] });
  const session = { app, proc };
  let out = '';
  let err = '';
  streams.set(app, session);
  session.done = new Promise((resolve) => {
    proc.stdout.setEncoding('utf8').on('data', (chunk) => { out = (out + chunk).slice(-65536); });
    proc.stderr.setEncoding('utf8').on('data', (chunk) => { err = (err + chunk).slice(-65536); });
    proc.on('error', (error) => { err = error.message; });
    proc.once('close', (code, signal) => {
      if (streams.get(app) === session) streams.delete(app);
      let json = null;
      try { json = JSON.parse(out.trim()); } catch { /* 原样返回诊断 */ }
      resolve({ code, out: out.trim(), err: err.trim() || signal, json });
    });
  });
  return session;
}

function waitForStream(session, milliseconds, signal) {
  if (signal?.aborted) return Promise.resolve(null);
  return new Promise((resolve) => {
    const finish = (result) => {
      clearTimeout(timer);
      signal?.removeEventListener('abort', abort);
      resolve(result);
    };
    const abort = () => finish(null);
    const timer = setTimeout(abort, milliseconds);
    signal?.addEventListener('abort', abort, { once: true });
    session.done.then(finish);
  });
}

function stopStream(session) {
  session.stopping ??= (async () => {
    session.proc.kill('SIGTERM');
    const result = await waitForStream(session, 1200);
    if (result) return result;
    session.proc.kill('SIGKILL');
    return waitForStream(session, 500);
  })();
  return session.stopping;
}

let closing;
let disconnected = false;

async function closeResources() {
  for (const controller of pending.values()) controller.abort();
  const streamsStopped = Promise.all([...streams.values()].map(stopStream));
  await commandQueue;
  const streamResults = await streamsStopped;
  const ghostResults = await Promise.all(['owned', 'external', 'manual'].map(async (scope) => {
    if (!instanceDir || !existsSync(path.join(instanceDir, scope))) return true;
    const result = await runWbcu(['ghost', 'stop', '--json'], { env: nativeEnv(scope), timeoutMs: 5000 });
    return !cliFailed(result) && result.json?.stopped === true;
  }));
  if (instanceDir) {
    rmSync(path.join(instanceDir, 'sessions'), { recursive: true, force: true });
    if (ghostResults.every(Boolean)) rmSync(instanceDir, { recursive: true, force: true });
  }
  return ghostResults.every(Boolean) && streamResults.every(Boolean);
}

function close() {
  closing ??= closeResources().catch((error) => {
    console.error(`wbcu MCP cleanup: ${error.message}`);
    return false;
  });
  return closing;
}

function disconnect(exitCode) {
  if (disconnected) return;
  disconnected = true;
  process.stdin.pause();
  void close().then((ok) => {
    if (!ok) console.error('wbcu MCP could not confirm private resource cleanup');
    process.exit(exitCode || (ok ? 0 : 1));
  });
}

// ---------- JSON-RPC over stdio ----------
function send(msg) {
  if (!disconnected) process.stdout.write(JSON.stringify(msg) + '\n');
}

function handle(msg) {
  const { id, method, params } = msg;
  const reply = (result) => send({ jsonrpc: '2.0', id, result });
  const fail = (code, message) => send({ jsonrpc: '2.0', id, error: { code, message } });

  if (method === 'notifications/cancelled') {
    pending.get(params?.requestId)?.abort();
    return;
  }
  if (id === undefined) return;

  switch (method) {
    case 'initialize':
      return reply({
        protocolVersion: PROTOCOL,
        capabilities: { tools: { listChanged: false } },
        serverInfo: SERVER_INFO,
      });
    case 'tools/list':
      return reply({ tools: TOOLS });
    case 'tools/call': {
      if (closing) return fail(-32603, 'MCP 正在关闭');
      if (pending.has(id)) return fail(-32600, '重复的请求 ID');
      const controller = new AbortController();
      const { signal } = controller;
      pending.set(id, controller);
      // Native AX snapshots are app-scoped. Keep inspection and mutation children
      // ordered within this connection while continuing to process stdio.
      commandQueue = commandQueue.then(async () => {
        try {
          if (signal.aborted) return;
          const result = await callTool(params?.name, params?.arguments ?? {}, signal);
          if (!signal.aborted) reply(result);
        } catch (error) {
          if (!signal.aborted) reply(toolError(`错误: ${error.message}`));
        } finally {
          pending.delete(id);
        }
      });
      return;
    }
    case 'ping':
      return reply({});
    case 'shutdown':
      return close().then((ok) => ok ? reply({}) : fail(-32603, '尚未确认私有资源退出'));
    default:
      return fail(-32601, `Method not found: ${method}`);
  }
}

let buf = '';
process.stdin.setEncoding('utf8');
process.stdin.on('data', (chunk) => {
  buf += chunk;
  let idx;
  while ((idx = buf.indexOf('\n')) >= 0) {
    const line = buf.slice(0, idx).trim();
    buf = buf.slice(idx + 1);
    if (!line) continue;
    try {
      handle(JSON.parse(line));
    } catch (e) {
      send({ jsonrpc: '2.0', id: null, error: { code: -32700, message: `parse error: ${e.message}` } });
    }
  }
});

process.stdin.on('end', () => disconnect(0));
process.stdin.on('error', () => disconnect(1));
process.stdout.on('error', () => disconnect(1));
for (const [signal, code] of [['SIGINT', 130], ['SIGTERM', 143]]) {
  process.once(signal, () => disconnect(code));
}
process.on('exit', () => {
  for (const { proc } of streams.values()) proc.kill('SIGKILL');
});
