import assert from 'node:assert/strict';

const conversions = await import('../src/lib/conversionTracking.ts');
const { getSignUpEventParams, signUpStorageKey } = conversions;

let passed = 0;
const check = (name, fn) => {
  fn();
  passed += 1;
  console.log(`PASS ${name}`);
};

check('sign_up fires only for this user and the active Clerk session', () => {
  const params = getSignUpEventParams('user_new', 'sess_now', {
    createdUserId: 'user_new',
    createdSessionId: 'sess_now',
    status: 'complete',
    strategy: 'oauth_google',
    emailAddress: 'a@example.com',
  });
  assert.deepEqual(params, { method: 'oauth_google' });
});

check('existing-user sign-in does not emit sign_up', () => {
  assert.equal(
    getSignUpEventParams('user_old', 'sess_now', {
      createdUserId: null,
      createdSessionId: null,
      status: null,
    }),
    null,
  );
  assert.equal(
    getSignUpEventParams('user_old', 'sess_now', {
      createdUserId: 'user_other',
      createdSessionId: 'sess_now',
      status: 'complete',
      strategy: 'oauth_google',
    }),
    null,
  );
});

check('completed sign-up from an older session does not emit', () => {
  assert.equal(
    getSignUpEventParams('user_new', 'sess_now', {
      createdUserId: 'user_new',
      createdSessionId: 'sess_old',
      status: 'complete',
      strategy: 'oauth_google',
    }),
    null,
  );
  assert.equal(
    getSignUpEventParams('user_new', null, {
      createdUserId: 'user_new',
      createdSessionId: 'sess_now',
      status: 'complete',
    }),
    null,
  );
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
