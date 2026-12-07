const PACK_CHECKOUT_KEY = 'deltaResume.packCheckout';

export type PackCheckoutStash = {
  resumeText: string;
  jobDescription: string;
  resumeName: string;
};

export const writePackCheckoutStash = (stash: PackCheckoutStash): void => {
  try {
    sessionStorage.setItem(PACK_CHECKOUT_KEY, JSON.stringify(stash));
  } catch {
    return;
  }
};

export const readPackCheckoutStash = (): PackCheckoutStash | null => {
  try {
    const stored = sessionStorage.getItem(PACK_CHECKOUT_KEY);
    if (!stored) return null;
    const parsed = JSON.parse(stored) as PackCheckoutStash;
    if (!parsed || typeof parsed !== 'object') return null;
    return {
      resumeText: typeof parsed.resumeText === 'string' ? parsed.resumeText : '',
      jobDescription: typeof parsed.jobDescription === 'string' ? parsed.jobDescription : '',
      resumeName: typeof parsed.resumeName === 'string' ? parsed.resumeName : '',
    };
  } catch {
    return null;
  }
};

export const clearPackCheckoutStash = (): void => {
  try {
    sessionStorage.removeItem(PACK_CHECKOUT_KEY);
  } catch {
    return;
  }
};
