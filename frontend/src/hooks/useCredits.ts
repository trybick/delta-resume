import { useCallback, useEffect, useRef, useState } from 'react';
import { getCredits } from '../lib/api';
import type { CreditStatus } from '../lib/types';

type UseCreditsResult = {
  credits: CreditStatus | null;
  outOfCredits: boolean;
  creditsLabel: string | null;
  isLoadingCredits: boolean;
  creditsError: boolean;
  loadCredits: () => Promise<void>;
};

type CreditLoad = {
  authSessionId: string | null;
  credits: CreditStatus | null;
  isLoadingCredits: boolean;
  creditsError: boolean;
};

export const useCredits = (authSessionId: string | null | undefined): UseCreditsResult => {
  const [load, setLoad] = useState<CreditLoad | null>(null);
  const currentSessionRef = useRef(authSessionId);
  currentSessionRef.current = authSessionId;
  const latestRequestRef = useRef(0);
  const loadCredits = useCallback(async () => {
    if (authSessionId === undefined || currentSessionRef.current !== authSessionId) return;
    const request = ++latestRequestRef.current;
    const isCurrent = () =>
      currentSessionRef.current === authSessionId && latestRequestRef.current === request;
    setLoad((current) => ({
      authSessionId,
      credits: current?.authSessionId === authSessionId ? current.credits : null,
      isLoadingCredits: true,
      creditsError: false,
    }));
    try {
      const credits = await getCredits();
      if (isCurrent())
        setLoad({ authSessionId, credits, isLoadingCredits: false, creditsError: false });
    } catch {
      if (isCurrent()) {
        setLoad({ authSessionId, credits: null, isLoadingCredits: false, creditsError: true });
      }
    }
  }, [authSessionId]);

  useEffect(() => {
    const refresh = () => {
      void loadCredits();
    };
    window.addEventListener('focus', refresh);
    document.addEventListener('visibilitychange', refresh);
    return () => {
      window.removeEventListener('focus', refresh);
      document.removeEventListener('visibilitychange', refresh);
    };
  }, [loadCredits]);

  const reloadedExpiryRef = useRef<string | null>(null);
  useEffect(() => {
    const expiresAt = load?.credits?.passExpiresAt;
    if (!expiresAt) return;
    const remainingMs = Date.parse(expiresAt) - Date.now();
    if (!Number.isFinite(remainingMs)) return;
    if (remainingMs <= 0) {
      if (reloadedExpiryRef.current === expiresAt) return;
      reloadedExpiryRef.current = expiresAt;
      void loadCredits();
      return;
    }
    const timer = window.setTimeout(() => {
      void loadCredits();
    }, remainingMs + 50);
    return () => window.clearTimeout(timer);
  }, [load?.credits?.passExpiresAt, loadCredits]);

  const currentLoad = load?.authSessionId === authSessionId ? load : null;
  const credits = currentLoad?.credits ?? null;
  const isLoadingCredits = currentLoad?.isLoadingCredits ?? true;
  const creditsError = currentLoad?.creditsError ?? false;
  const outOfCredits = credits !== null && credits.remaining <= 0;

  const creditsLabel =
    credits === null || credits.plan === 'pro'
      ? null
      : credits.plan === 'pass'
        ? `Pass · ${credits.remaining} left`
        : `${credits.remaining} free ${credits.remaining === 1 ? 'credit' : 'credits'}`;

  return {
    credits,
    outOfCredits,
    creditsLabel,
    isLoadingCredits,
    creditsError,
    loadCredits,
  };
};
