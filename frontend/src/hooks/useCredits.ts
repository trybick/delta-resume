import { useCallback, useState } from 'react';
import { getCredits } from '../lib/api';
import type { CreditStatus } from '../lib/types';

type UseCreditsResult = {
  credits: CreditStatus | null;
  outOfCredits: boolean;
  creditsLabel: string | null;
  isLoadingCredits: boolean;
  creditsError: boolean;
  loadCredits: () => Promise<CreditStatus | null>;
};

export const useCredits = (): UseCreditsResult => {
  const [credits, setCredits] = useState<CreditStatus | null>(null);
  const [isLoadingCredits, setIsLoadingCredits] = useState(true);
  const [creditsError, setCreditsError] = useState(false);

  const loadCredits = useCallback(async () => {
    setIsLoadingCredits(true);
    setCreditsError(false);
    try {
      const next = await getCredits();
      setCredits(next);
      return next;
    } catch {
      setCredits(null);
      setCreditsError(true);
      return null;
    } finally {
      setIsLoadingCredits(false);
    }
  }, []);

  const outOfCredits = credits !== null && credits.remaining <= 0;

  const packRemaining = credits?.packRemaining ?? 0;
  const creditsLabel =
    credits === null
      ? null
      : credits.plan === 'pro'
        ? null
        : packRemaining > 0
          ? `${credits.remaining} ${credits.remaining === 1 ? 'run' : 'runs'}`
          : `${credits.remaining} free ${credits.remaining === 1 ? 'run' : 'runs'}`;

  return {
    credits,
    outOfCredits,
    creditsLabel,
    isLoadingCredits,
    creditsError,
    loadCredits,
  };
};
