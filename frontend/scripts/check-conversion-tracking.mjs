import assert from 'node:assert/strict';

const {
  getPaidProCheckoutPurchase,
  getSignUpEventParams,
  signUpStorageKey,
} = await import('../src/lib/conversionTracking.ts');

const paidProCheckout = (overrides = {}) => ({
  id: 'pay_new',
  status: 'paid',
  chargeType: 'checkout',
  paidAt: new Date('2026-12-03T23:00:00Z'),
  amount: { amountFormatted: '96.00', currency: 'usd' },
  subscriptionItem: { plan: { id: 'plan_pro', name: 'Pro', slug: 'pro' } },
  ...overrides,
});

let passed = 0;
const check = (name, fn) => {
  fn();
  passed += 1;
  console.log(`PASS ${name}`);
};

check('sign_up fires only for completed Clerk sign-up of this user', () => {
  const params = getSignUpEventParams('user_new', {
    createdUserId: 'user_new',
    status: 'complete',
    strategy: 'oauth_google',
    emailAddress: 'a@example.com',
  });
  assert.deepEqual(params, { method: 'oauth_google' });
});

check('existing-user sign-in does not emit sign_up', () => {
  assert.equal(
    getSignUpEventParams('user_old', {
      createdUserId: null,
      status: null,
      strategy: null,
      emailAddress: null,
    }),
    null,
  );
  assert.equal(
    getSignUpEventParams('user_old', {
      createdUserId: 'user_other',
      status: 'complete',
      strategy: 'oauth_google',
    }),
    null,
  );
  assert.equal(
    getSignUpEventParams('user_old', {
      createdUserId: 'user_old',
      status: 'missing_requirements',
    }),
    null,
  );
});

check('young returning account without a completed sign-up is ignored', () => {
  assert.equal(
    getSignUpEventParams('user_returning', {
      createdUserId: null,
      status: 'abandoned',
    }),
    null,
  );
});

check('second new account uses a different storage key', () => {
  assert.notEqual(signUpStorageKey('user_a'), signUpStorageKey('user_b'));
});

check('purchase uses paid checkout payment, not catalog or stale subscription', () => {
  const knownIds = new Set(['pay_old_canceled', 'subitem_stale']);
  const purchase = getPaidProCheckoutPurchase(
    [
      paidProCheckout({
        id: 'pay_old_canceled',
        amount: { amountFormatted: '120.00', currency: 'usd' },
      }),
      paidProCheckout({
        id: 'pay_new',
        amount: { amountFormatted: '84.00', currency: 'usd' },
      }),
    ],
    knownIds,
  );
  assert.deepEqual(purchase, {
    transaction_id: 'pay_new',
    value: 84,
    currency: 'USD',
    items: [{ item_id: 'plan_pro', item_name: 'Pro', price: 84, quantity: 1 }],
  });
});

check('purchase is skipped without a new paid checkout id', () => {
  assert.equal(
    getPaidProCheckoutPurchase(
      [paidProCheckout({ id: 'pay_old_canceled' })],
      new Set(['pay_old_canceled']),
    ),
    null,
  );
  assert.equal(
    getPaidProCheckoutPurchase([paidProCheckout({ status: 'pending' })], new Set()),
    null,
  );
  assert.equal(
    getPaidProCheckoutPurchase([paidProCheckout({ chargeType: 'recurring' })], new Set()),
    null,
  );
  assert.equal(
    getPaidProCheckoutPurchase([paidProCheckout({ paidAt: null })], new Set()),
    null,
  );
  assert.equal(
    getPaidProCheckoutPurchase(
      [
        paidProCheckout({
          subscriptionItem: { plan: { id: 'plan_free', name: 'Free', slug: 'free_user' } },
        }),
      ],
      new Set(),
    ),
    null,
  );
});

check('zero-charge paid checkout still uses the charged amount', () => {
  const purchase = getPaidProCheckoutPurchase(
    [paidProCheckout({ amount: { amountFormatted: '0.00', currency: 'usd' } })],
    new Set(),
  );
  assert.equal(purchase?.value, 0);
  assert.equal(purchase?.transaction_id, 'pay_new');
  assert.equal(purchase?.items[0].quantity, 1);
});

console.log(`${passed} checks passed`);
