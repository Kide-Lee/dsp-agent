#!/usr/bin/env node
/**
 * 单 sidecar 多窗口（真实构建物 + 多用例离线）：
 * - 两个连接各自 ready；配置改动广播且不回环；
 * - 同存档会话变更广播给另一窗口，按存档隔离；
 * - 最后一条连接断开后宽限自退；仍有连接时不退。
 */

import { existsSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { startSidecar, connect, delay, check, summary, FAKE_KEY } from './helpers.mjs';
import { RunRegistry } from '../dist/workspace.js';

const s = await startSidecar({ agent: 'pi', token: 'multi-token' });
let a;
let b;
let c;
try {
  console.log('── 连接/quota ──');
  a = await connect(s.port, { token: s.token });
  b = await connect(s.port, { token: s.token });
  check('A ready', a.frames.some((f) => f.type === 'ready'));
  check('B ready', b.frames.some((f) => f.type === 'ready'));
  const health = await (await fetch(`http://127.0.0.1:${s.port}/health`)).json();
  check('health 宣告共享实例', health.shared === true && health.pid === s.proc.pid, JSON.stringify(health));
  check('health 统计到两个 ready 连接', health.connections?.ready === 2, JSON.stringify(health));

  const registry = new RunRegistry();
  check('同连接同会话可入队', registry.tryAcquire('s', 'c', 'A') && registry.tryAcquire('s', 'c', 'A'));
  check('另一连接同会话被拒', registry.tryAcquire('s', 'c', 'B') === false);
  registry.release('s', 'c', 'A');
  check('首个完成后仍占用（同连接还有排队）', registry.ownerOf('s', 'c') === 'A');
  registry.release('s', 'c', 'A');
  check('同连接计数释放后可换连接', registry.tryAcquire('s', 'c', 'B') === true);
  check('不同会话不受影响', registry.tryAcquire('s', 'other', 'A') === true);

  console.log('── 存档上下文/共享历史 ──');
  a.send({ v: 1, id: 'bind-a', type: 'save.bind', payload: { saveKey: 'saveA', saveName: 'A' } });
  b.send({ v: 1, id: 'bind-b', type: 'save.bind', payload: { saveKey: 'saveA', saveName: 'A' } });
  await a.waitFor((f) => f.type === 'save.bound' && f.replyTo === 'bind-a');
  await b.waitFor((f) => f.type === 'save.bound' && f.replyTo === 'bind-b');
  c = await connect(s.port, { token: s.token });
  c.send({ v: 1, id: 'bind-c', type: 'save.bind', payload: { saveKey: 'saveB', saveName: 'B' } });
  await c.waitFor((f) => f.type === 'save.bound' && f.replyTo === 'bind-c');
  check('C 只看到 B 存档的上下文', c.frames.find((f) => f.replyTo === 'bind-c')?.payload.saveKey === 'saveB');

  a.send({ v: 1, id: 'new-a', type: 'conversation.create', payload: {} });
  const created = await a.waitFor((f) => f.type === 'conversation.created' && f.replyTo === 'new-a');
  const createdId = created.payload.conversation.id;
  const notice = await b.waitFor((f) => f.type === 'workspace.changed' && f.payload?.saveKey === 'saveA');
  check('A 新建 → B 收到 workspace.changed', notice.payload.reason === 'created' && notice.payload.conversationId === createdId);
  check('不同存档的 C 没收到 A 的通知', !c.frames.some((f) => f.type === 'workspace.changed'));

  b.send({ v: 1, id: 'resync-b', type: 'save.bind', payload: { saveKey: 'saveA', saveName: 'A' } });
  const resynced = await b.waitFor((f) => f.type === 'save.bound' && f.replyTo === 'resync-b');
  check('B 刷新后看到 A 新建的会话', resynced.payload.conversations.some((x) => x.id === createdId));

  console.log('── 配置实时广播 ──');
  const before = b.frames.filter((f) => f.type === 'config.state').length;
  a.send({ v: 1, id: 'cfg-1', type: 'config.set', payload: { thinkingLevel: 'low', permissionLevel: 'limited' } });
  await a.waitFor((f) => f.type === 'config.state' && f.replyTo === 'cfg-1');
  await delay(250);
  const pushed = b.frames.filter((f) => f.type === 'config.state');
  check('B 收到 A 改的配置（有且不刷屏）', pushed.length === before + 1, `${before}→${pushed.length}`);
  check('B 看到 thinkingLevel=low', pushed.at(-1)?.payload.thinkingLevel === 'low', JSON.stringify(pushed.at(-1)?.payload));
  check('广播帧不含明文 Key', !b.raws.some((raw) => raw.includes(FAKE_KEY)) && !JSON.stringify(pushed).includes(FAKE_KEY));
  a.send({ v: 1, id: 'cfg-key', type: 'config.set', payload: { apiKey: FAKE_KEY } });
  await a.waitFor((f) => f.type === 'config.state' && f.replyTo === 'cfg-key');
  await delay(250);
  check('Key 只脱敏广播', !b.raws.some((raw) => raw.includes(FAKE_KEY)));
  check('配置变更未形成广播回环', b.frames.filter((f) => f.type === 'config.state').length <= before + 3,
    String(b.frames.filter((f) => f.type === 'config.state').length));

  console.log('── 生命周期：仍有连接不退，最后断开宽限自退 ──');
  a.close();
  await delay(700);
  check('A 断开后 sidecar 仍活着（B/C 仍连）', s.proc.exitCode === null);
  const r = await connect(s.port, { token: s.token });
  check('第三方窗口还能加入', r.frames.some((f) => f.type === 'ready'));
  r.close();
  b.close();
  c.close();
  const exited = await Promise.race([
    new Promise((resolve) => s.proc.once('exit', (code) => resolve(code))),
    delay(13000).then(() => 'timeout'),
  ]);
  check('最后连接断开后 10 秒宽限自退', exited === 0, String(exited));
  const runtimeGone = !existsSync(join(s.dataDir, 'runtime.json'));
  check('退出清掉自己的 runtime.json', runtimeGone);
  if (exited === 'timeout') s.stop();
  const dataDir = s.dataDir;
  s.stop();
  rmSync(dataDir, { recursive: true, force: true });
} catch (err) {
  console.error(err);
  try { a?.close(); b?.close(); c?.close(); s.stop(); } catch { /* ignore */ }
  process.exitCode = 1;
}
if (!summary('多窗口共享 sidecar ')) process.exitCode = 1;
