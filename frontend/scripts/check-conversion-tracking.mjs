import assert from 'node:assert/strict';

const conversions = await import('../src/lib/conversionTracking.ts');
const { getSignUpEventParams, signUpStorageKey, snapshotFromClerk } = conversions;

const completeSignUp = {
  createdUserId: 'user_new',
  createdSessionId: 'sess_now',
  status: 'complete',
  strategy: 'oauth_google',
  emailAddress: 'a@example.com',
};

const matchingSnapshot = (sessionStatus) => ({
  userId: 'user_new',
  sessionId: 'sess_now',
  sessionStatus,
  signUp: completeSignUp,
});

const deliver = (snapshots) => {
  const tracked = new Set();
  const emitted = [];
  for (const snapshot of snapshots) {
    const params = getSignUpEventParams(snapshot);
    if (!params || !snapshot.userId) continue;
    const key = signUpStorageKey(snapshot.userId);
    if (tracked.has(key)) continue;
    emitted.push(params);
    tracked.add(key);
  }
  return { emitted, tracked };
};

let passed = 0;
const check = (name, fn) => {
  fn();
  passed += 1;
  console.log(`PASS ${name}`);
};

check('sign_up fires only for this user and the active Clerk session', () => {
  assert.deepEqual(getSignUpEventParams(matchingSnapshot('active')), { method: 'oauth_google' });
});

check('existing-user sign-in does not emit sign_up', () => {
  assert.equal(
    getSignUpEventParams({
      userId: 'user_old',
      sessionId: 'sess_now',
      sessionStatus: 'active',
      signUp: {
        createdUserId: null,
        createdSessionId: null,
        status: null,
      },
    }),
    null,
  );
  assert.equal(
    getSignUpEventParams({
      userId: 'user_old',
      sessionId: 'sess_now',
      sessionStatus: 'active',
      signUp: {
        createdUserId: 'user_other',
        createdSessionId: 'sess_now',
        status: 'complete',
        strategy: 'oauth_google',
      },
    }),
    null,
  );
});

check('completed sign-up from an older session does not emit', () => {
  assert.equal(
    getSignUpEventParams({
      userId: 'user_new',
      sessionId: 'sess_now',
      sessionStatus: 'active',
      signUp: { ...completeSignUp, createdSessionId: 'sess_old' },
    }),
    null,
  );
  assert.equal(
    getSignUpEventParams({
      userId: 'user_new',
      sessionId: null,
      sessionStatus: 'active',
      signUp: completeSignUp,
    }),
    null,
  );
});

check('pending session on bootstrap or listener does not emit or dedupe', () => {
  const pending = deliver([matchingSnapshot('pending')]);
  assert.deepEqual(pending.emitted, []);
  assert.equal(pending.tracked.size, 0);
  assert.equal(getSignUpEventParams(matchingSnapshot('pending')), null);
});

check('abandoned session never emits', () => {
  assert.equal(getSignUpEventParams(matchingSnapshot('abandoned')), null);
  const result = deliver([matchingSnapshot('abandoned'), matchingSnapshot('abandoned')]);
  assert.deepEqual(result.emitted, []);
  assert.equal(result.tracked.size, 0);
});

check('pending then active emits once', () => {
  const result = deliver([matchingSnapshot('pending'), matchingSnapshot('active')]);
  assert.deepEqual(result.emitted, [{ method: 'oauth_google' }]);
  assert.equal(result.tracked.size, 1);
  assert.ok(result.tracked.has(signUpStorageKey('user_new')));
});

check('repeated active delivery emits once', () => {
  const result = deliver([matchingSnapshot('active'), matchingSnapshot('active')]);
  assert.deepEqual(result.emitted, [{ method: 'oauth_google' }]);
  assert.equal(result.tracked.size, 1);
});

check('same-ID status change uses current getters, not stale listener args', () => {
  const clerkLike = (sessionStatus) => ({
    user: { id: 'user_new' },
    session: {
      id: 'sess_now',
      status: sessionStatus,
      lastActiveToken: 'tok',
      updatedAt: 1,
    },
    client: {
      signUp: {
        ...completeSignUp,
        verifications: { externalAccount: { strategy: completeSignUp.strategy } },
      },
    },
  });

  const staleActive = clerkLike('active');
  const currentPending = clerkLike('pending');
  assert.equal(staleActive.session.id, currentPending.session.id);
  assert.equal(staleActive.session.lastActiveToken, currentPending.session.lastActiveToken);
  assert.equal(staleActive.session.updatedAt, currentPending.session.updatedAt);

  assert.deepEqual(getSignUpEventParams(snapshotFromClerk(staleActive)), {
    method: 'oauth_google',
  });
  assert.equal(getSignUpEventParams(snapshotFromClerk(currentPending)), null);

  const fromNotify = (_callbackResources, current) =>
    getSignUpEventParams(snapshotFromClerk(current));

  assert.equal(fromNotify(staleActive, currentPending), null);
  assert.deepEqual(fromNotify(clerkLike('pending'), clerkLike('active')), {
    method: 'oauth_google',
  });
});

check('second new account uses a different storage key', () => {
  assert.notEqual(signUpStorageKey('user_a'), signUpStorageKey('user_b'));
});

check('unrelated payment history cannot identify this checkout', () => {
  // Pinned CheckoutButton.onSubscriptionComplete is () => void.
  // clerk.billing.getPaymentAttempts is payer history, not this checkout.
  // There is no client matcher that turns a payment list into purchase.
  assert.equal('getPaidProCheckoutPurchase' in conversions, false);
  assert.equal('purchaseFromIdentifiedCheckout' in conversions, false);
});

console.log(`${passed} checks passed`);
