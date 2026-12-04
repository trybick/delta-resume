import { useEffect, useState } from 'react';
import { useAuth } from '@clerk/clerk-react';
import { ApiError, getPassStatus } from '../lib/api';
import {
  clearPendingPassReceipt,
  readPendingPassReceipt,
  rememberPendingPassReceipt,
} from '../lib/passPendingReceipt';

const POLL_INTERVAL_MS = 2_000;
const POLL_WINDOW_MS = 30_000;

export const usePassAuthSessionId = () => useAuth().sessionId;

export type PassConfirmation =
  | { kind: 'checking' | 'unconfirmed' | 'error' | 'authError' }
  | { kind: 'confirmed'; expiresAt: string };

type ConfirmationResult = {
  checkoutSessionId: string;
  authSessionId: string;
  attempt: number;
  status: PassConfirmation;
};

export const usePassConfirmation = (
  checkoutSessionId: string | undefined,
  authSessionId: string | undefined | null,
  loadCredits: () => Promise<void>,
) => {
  const { userId } = useAuth();
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<ConfirmationResult | null>(null);
  const [pendingSessionId, setPendingSessionId] = useState<string | undefined>();

  useEffect(() => {
    if (userId && checkoutSessionId) rememberPendingPassReceipt(userId, checkoutSessionId);
    setPendingSessionId(readPendingPassReceipt(userId));
  }, [checkoutSessionId, userId]);

  const sessionToPoll = checkoutSessionId ?? pendingSessionId;

  useEffect(() => {
    if (!sessionToPoll || !authSessionId || !userId) return;

    const controller = new AbortController();
    let timer: number;
    const finish = (status: PassConfirmation) => {
      if (controller.signal.aborted) return;
      window.clearTimeout(deadline);
      window.clearTimeout(timer);
      controller.abort();
      if (status.kind === 'confirmed') clearPendingPassReceipt(userId, sessionToPoll);
      setResult({ status, authSessionId, checkoutSessionId: sessionToPoll, attempt });
    };

    const deadline = window.setTimeout(() => finish({ kind: 'unconfirmed' }), POLL_WINDOW_MS);

    const poll = async () => {
      const { signal } = controller;
      try {
        const status = await getPassStatus(sessionToPoll, signal);
        if (signal.aborted) return;
        if (status) {
          if (!Number.isFinite(Date.parse(status.expiresAt))) {
            finish({ kind: 'error' });
            return;
          }
          finish({ kind: 'confirmed', expiresAt: status.expiresAt });
          void loadCredits();
        } else {
          timer = window.setTimeout(() => void poll(), POLL_INTERVAL_MS);
        }
      } catch (error) {
        if (signal.aborted) return;
        if (error instanceof ApiError && (error.status === 401 || error.status === 403)) {
          finish({ kind: 'authError' });
        } else if (error instanceof ApiError && error.status === 429) {
          finish({ kind: 'error' });
        } else {
          timer = window.setTimeout(() => void poll(), POLL_INTERVAL_MS);
        }
      }
    };
    // Let other auth effects settle before looking up the bearer token.
    timer = window.setTimeout(() => void poll(), 0);

    return () => {
      controller.abort();
      window.clearTimeout(deadline);
      window.clearTimeout(timer);
    };
  }, [attempt, authSessionId, loadCredits, sessionToPoll, userId]);

  const status: PassConfirmation =
    result !== null &&
    result.checkoutSessionId === sessionToPoll &&
    result.authSessionId === authSessionId &&
    result.attempt === attempt
      ? result.status
      : sessionToPoll && authSessionId
        ? { kind: 'checking' }
        : { kind: 'unconfirmed' };
  return { status, sessionId: sessionToPoll, retry: () => setAttempt((current) => current + 1) };
};
