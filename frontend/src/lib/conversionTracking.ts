// Clerk CheckoutButton.onSubscriptionComplete is () => void and payment
// history is not scoped to that checkout, so this module does not emit
// purchase or parse charged amounts. subscription_complete stays in the paywall.

export type SignUpSignal = {
  createdUserId: string | null;
  createdSessionId: string | null;
  status: string | null;
  strategy?: string | null;
  emailAddress?: string | null;
};

export const signUpStorageKey = (userId: string): string =>
  `delta-resume:signup-event:${userId}`;

export const getSignUpEventParams = (
  userId: string,
  sessionId: string | null | undefined,
  signUp: SignUpSignal,
): Record<string, string> | null => {
  if (!sessionId) return null;
  if (signUp.status !== 'complete') return null;
  if (signUp.createdUserId !== userId) return null;
  if (signUp.createdSessionId !== sessionId) return null;

  const method = signUp.strategy || (signUp.emailAddress ? 'email' : undefined);
  return method ? { method } : {};
};
