export type SignUpSignal = {
  createdUserId: string | null;
  status: string | null;
  strategy?: string | null;
  emailAddress?: string | null;
};

export const signUpStorageKey = (userId: string): string =>
  `delta-resume:signup-event:${userId}`;

export const getSignUpEventParams = (
  userId: string,
  signUp: SignUpSignal,
): Record<string, string> | null => {
  if (signUp.status !== 'complete' || signUp.createdUserId !== userId) {
    return null;
  }

  const method = signUp.strategy || (signUp.emailAddress ? 'email' : undefined);
  return method ? { method } : {};
};

export type PaymentAttemptLike = {
  id: string;
  status: string;
  chargeType: string;
  paidAt: Date | null;
  amount: { amountFormatted: string; currency: string } | null;
  subscriptionItem: { plan: { id: string; name: string; slug: string } };
};

export type PurchaseEventParams = {
  transaction_id: string;
  value: number;
  currency: string;
  items: Array<{
    item_id: string;
    item_name: string;
    price: number;
    quantity: number;
  }>;
};

export const getPaidProCheckoutPurchase = (
  payments: PaymentAttemptLike[],
  knownIds: ReadonlySet<string>,
): PurchaseEventParams | null => {
  const payment = payments.find(
    (item) =>
      !knownIds.has(item.id) &&
      item.status === 'paid' &&
      item.chargeType === 'checkout' &&
      item.subscriptionItem.plan.slug === 'pro' &&
      item.paidAt !== null &&
      item.amount !== null &&
      item.id !== '',
  );
  if (!payment?.amount) return null;

  const currency = payment.amount.currency.toUpperCase();
  const value = Number(payment.amount.amountFormatted);
  if (!currency || !Number.isFinite(value)) return null;

  return {
    transaction_id: payment.id,
    value,
    currency,
    items: [
      {
        item_id: payment.subscriptionItem.plan.id,
        item_name: payment.subscriptionItem.plan.name,
        price: value,
        quantity: 1,
      },
    ],
  };
};
