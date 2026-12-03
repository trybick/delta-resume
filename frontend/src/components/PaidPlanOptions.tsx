import { useEffect, useRef, useState, type ReactNode } from 'react';
import { Alert, Button, Paper, SegmentedControl, Skeleton, Stack, Text } from '@mantine/core';
import { getGaAttribution } from '../lib/analytics';
import { ApiError, getPassOffer, startPassCheckout } from '../lib/api';

type PaidPlanOptionsProps = {
  allowPass: boolean;
  onCreditsChange: () => void;
  children: ReactNode;
};

type OfferState =
  | { kind: 'loading' | 'unavailable' | 'error' }
  | { kind: 'available'; price: string; value: number; currency: string };

const PassCheckout = ({
  price,
  value,
  currency,
  onCreditsChange,
}: {
  price: string;
  value: number;
  currency: string;
  onCreditsChange: () => void;
}) => {
  const [isStarting, setIsStarting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const checkoutRef = useRef<AbortController | null>(null);

  useEffect(() => {
    const handlePageShow = (event: PageTransitionEvent) => {
      if (!event.persisted) return;
      checkoutRef.current?.abort();
      checkoutRef.current = null;
      setIsStarting(false);
      onCreditsChange();
    };
    window.addEventListener('pageshow', handlePageShow);
    return () => {
      window.removeEventListener('pageshow', handlePageShow);
      checkoutRef.current?.abort();
      checkoutRef.current = null;
    };
  }, [onCreditsChange]);

  const handleCheckout = async () => {
    if (checkoutRef.current) return;
    const controller = new AbortController();
    checkoutRef.current = controller;
    setIsStarting(true);
    setError(null);
    let redirected = false;
    try {
      const attribution = await getGaAttribution();
      if (controller.signal.aborted) return;
      const { url } = await startPassCheckout({ ...attribution, value, currency }, controller.signal);
      if (controller.signal.aborted) return;
      window.location.assign(url);
      redirected = true;
    } catch (error) {
      if (controller.signal.aborted) return;
      if (error instanceof ApiError && error.status === 409) {
        setError(error.message);
        onCreditsChange();
      } else if (error instanceof ApiError && (error.status === 401 || error.status === 403)) {
        setError('Sign in again before starting checkout.');
      } else if (error instanceof ApiError && error.status === 404) {
        setError('The 30-day pass is currently unavailable.');
      } else {
        setError('Couldn’t open checkout. Please try again.');
      }
    } finally {
      if (!redirected && checkoutRef.current === controller) {
        checkoutRef.current = null;
        setIsStarting(false);
      }
    }
  };

  return (
    <Paper p="lg" radius="lg" withBorder>
      <Stack gap="md">
        <div>
          <Text fw={700} size="xl">
            30-day pass
          </Text>
          <Text fw={700} size="1.75rem">
            {price}
          </Text>
        </div>
        <Text size="sm">100 tailor runs to use within 30 days.</Text>
        <Text size="sm" c="dimmed">
          One-time payment. No renewal. If you subscribe to Pro while a pass is active, Pro credits
          are used first; the pass keeps its 30-day window and remaining runs.
        </Text>
        {error && (
          <Alert color="orange" role="alert">
            {error}
          </Alert>
        )}
        <Button size="md" fullWidth loading={isStarting} onClick={() => void handleCheckout()}>
          Buy 30-day pass
        </Button>
      </Stack>
    </Paper>
  );
};

const AvailablePaidPlans = ({
  onCreditsChange,
  children,
}: Omit<PaidPlanOptionsProps, 'allowPass'>) => {
  const [offer, setOffer] = useState<OfferState>({ kind: 'loading' });
  const [selected, setSelected] = useState('pass');
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    void getPassOffer(controller.signal)
      .then((offer) => {
        if (controller.signal.aborted) return;
        if (!offer) {
          setOffer({ kind: 'unavailable' });
          return;
        }
        if (!Number.isFinite(offer.value) || offer.value <= 0)
          throw new Error('Invalid pass price.');
        const price = new Intl.NumberFormat(undefined, {
          style: 'currency',
          currency: offer.currency,
        }).format(offer.value);
        setOffer({ kind: 'available', price, value: offer.value, currency: offer.currency });
      })
      .catch(() => {
        if (!controller.signal.aborted) setOffer({ kind: 'error' });
      });
    return () => controller.abort();
  }, [attempt]);

  return (
    <Stack gap="md">
      {offer.kind === 'loading' && selected === 'pass' && <Skeleton height={150} radius="lg" />}
      {offer.kind === 'loading' && selected === 'pass' && (
        <Button variant="subtle" onClick={() => setSelected('pro')}>
          See Pro
        </Button>
      )}
      {offer.kind === 'error' && (
        <Alert color="orange">
          Couldn’t load the 30-day pass price.{' '}
          <Button
            size="compact-xs"
            variant="subtle"
            onClick={() => {
              setOffer({ kind: 'loading' });
              setAttempt((current) => current + 1);
            }}
          >
            Retry
          </Button>
        </Alert>
      )}
      {offer.kind === 'available' && (
        <SegmentedControl
          aria-label="Choose a plan"
          fullWidth
          value={selected}
          onChange={setSelected}
          data={[
            { label: '30-day pass', value: 'pass' },
            { label: 'Pro subscription', value: 'pro' },
          ]}
        />
      )}
      {offer.kind === 'available' && selected === 'pass' ? (
        <PassCheckout
          price={offer.price}
          value={offer.value}
          currency={offer.currency}
          onCreditsChange={onCreditsChange}
        />
      ) : (
        (offer.kind !== 'loading' || selected === 'pro') && children
      )}
    </Stack>
  );
};

const PaidPlanOptions = ({ allowPass, onCreditsChange, children }: PaidPlanOptionsProps) =>
  allowPass ? (
    <AvailablePaidPlans onCreditsChange={onCreditsChange}>{children}</AvailablePaidPlans>
  ) : (
    children
  );

export default PaidPlanOptions;
