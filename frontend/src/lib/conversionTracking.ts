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

export type SignUpSnapshot = {
  userId: string | null | undefined;
  sessionId: string | null | undefined;
  sessionStatus: string | null | undefined;
  signUp: SignUpSignal;
};

export type ClerkSignUpSource = {
  user?: { id: string } | null;
  session?: { id: string; status: string } | null;
  client?: {
    signUp: {
      createdUserId: string | null;
      createdSessionId: string | null;
      status: string | null;
      emailAddress: string | null;
      verifications: { externalAccount: { strategy: string | null } };
    };
  } | null;
};

export const signUpStorageKey = (userId: string): string =>
  `delta-resume:signup-event:${userId}`;

export const snapshotFromClerk = (source: ClerkSignUpSource): SignUpSnapshot => ({
  userId: source.user?.id,
  sessionId: source.session?.id,
  sessionStatus: source.session?.status,
  signUp: {
    createdUserId: source.client?.signUp.createdUserId ?? null,
    createdSessionId: source.client?.signUp.createdSessionId ?? null,
    status: source.client?.signUp.status ?? null,
    strategy: source.client?.signUp.verifications.externalAccount.strategy,
    emailAddress: source.client?.signUp.emailAddress,
  },
});

export const getSignUpEventParams = (snapshot: SignUpSnapshot): Record<string, string> | null => {
  if (!snapshot.userId || !snapshot.sessionId) return null;
  if (snapshot.sessionStatus !== 'active') return null;
  if (snapshot.signUp.status !== 'complete') return null;
  if (snapshot.signUp.createdUserId !== snapshot.userId) return null;
  if (snapshot.signUp.createdSessionId !== snapshot.sessionId) return null;

  const method = snapshot.signUp.strategy || (snapshot.signUp.emailAddress ? 'email' : undefined);
  return method ? { method } : {};
};
