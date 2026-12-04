const STORAGE_KEY = 'deltaResumePassPendingReceipt';

type PendingReceipt = {
  userId: string;
  sessionId: string;
};

const readStore = (): PendingReceipt | null => {
  try {
    const raw = window.localStorage.getItem(STORAGE_KEY);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as Partial<PendingReceipt>;
    if (typeof parsed.userId !== 'string' || typeof parsed.sessionId !== 'string') return null;
    return { userId: parsed.userId, sessionId: parsed.sessionId };
  } catch {
    return null;
  }
};

export const rememberPendingPassReceipt = (userId: string, sessionId: string) => {
  window.localStorage.setItem(STORAGE_KEY, JSON.stringify({ userId, sessionId }));
};

export const readPendingPassReceipt = (userId: string | null | undefined): string | undefined => {
  if (!userId) return undefined;
  const pending = readStore();
  return pending?.userId === userId ? pending.sessionId : undefined;
};

export const clearPendingPassReceipt = (userId: string, sessionId?: string) => {
  const pending = readStore();
  if (!pending || pending.userId !== userId) return;
  if (sessionId && pending.sessionId !== sessionId) return;
  window.localStorage.removeItem(STORAGE_KEY);
};
