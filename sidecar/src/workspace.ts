/**
 * 共享 sidecar 的跨连接会话运行登记。
 *
 * 同一连接对同一会话的连续 prompt 仍按原行为排队；另一个连接在该会话
 * 已有运行（或正在排队启动）时立即拒绝，避免两个窗口同时写同一份会话文件。
 */
export class RunRegistry {
  private readonly active = new Map<string, { owner: string; count: number }>();

  private static key(saveKey: string | null, conversationId: string): string {
    return `${saveKey ?? ''}\u0000${conversationId}`;
  }

  tryAcquire(saveKey: string | null, conversationId: string, owner: string): boolean {
    const key = RunRegistry.key(saveKey, conversationId);
    const current = this.active.get(key);
    if (current && current.owner !== owner) return false;
    if (current) current.count += 1;
    else this.active.set(key, { owner, count: 1 });
    return true;
  }

  release(saveKey: string | null, conversationId: string, owner: string): void {
    const key = RunRegistry.key(saveKey, conversationId);
    const current = this.active.get(key);
    if (!current || current.owner !== owner) return;
    current.count -= 1;
    if (current.count <= 0) this.active.delete(key);
  }

  /** 当前是谁占着（测试/诊断用）；无人时 null。 */
  ownerOf(saveKey: string | null, conversationId: string): string | null {
    return this.active.get(RunRegistry.key(saveKey, conversationId))?.owner ?? null;
  }
}
