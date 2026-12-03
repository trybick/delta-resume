import { useState } from 'react';
import {
  Badge,
  Button,
  Group,
  Paper,
  SegmentedControl,
  Skeleton,
  Stack,
  Text,
} from '@mantine/core';
import { SignedIn, useUser } from '@clerk/clerk-react';
import { CheckoutButton } from '@clerk/clerk-react/experimental';
import { IconSparkles } from '@tabler/icons-react';
import { AnalyticsEvents, trackEvent } from '../lib/analytics';
import { proAccent } from '../lib/proAccent';
import { useProPlan } from '../hooks/useProPlan';
import { PRO_FEATURES } from '../lib/proPlan';
import FeatureRow from './FeatureRow';

type BillingPeriod = 'month' | 'annual';

type ProPlanShowcaseProps = {
  onCheckoutOpen: () => void;
  onSubscriptionComplete: (billingPeriod: BillingPeriod) => void;
};

const ProPlanShowcase = ({ onCheckoutOpen, onSubscriptionComplete }: ProPlanShowcaseProps) => {
  const { isSignedIn } = useUser();
  const [billingPeriod, setBillingPeriod] = useState<BillingPeriod>('annual');
  const {
    monthlyPrice,
    annualMonthlyPrice,
    annualSavingsPercent,
    planId,
    isLoading: isLoadingProPrice,
  } = useProPlan();

  const displayedPrice = billingPeriod === 'annual' ? annualMonthlyPrice : monthlyPrice;
  const showAnnualSavings = billingPeriod === 'annual' && annualSavingsPercent != null;

  const subscribeButton = (
    <Button
      size="md"
      fullWidth
      variant="gradient"
      gradient={{ ...proAccent.gradient, deg: 45 }}
      leftSection={<IconSparkles size={18} />}
    >
      Subscribe to Pro
    </Button>
  );

  return (
    <Paper
      p="lg"
      radius="lg"
      style={{
        border: '1px solid var(--mantine-color-cyan-9)',
        background:
          'linear-gradient(160deg, rgba(34, 184, 207, 0.08) 0%, rgba(34, 139, 230, 0.04) 60%, transparent 100%)',
      }}
    >
      <Stack gap="lg">
        <Group justify="space-between" align="flex-start">
          <Stack gap={4}>
            <Group gap="xs">
              <Text
                fw={700}
                size="xl"
                variant="gradient"
                gradient={{ ...proAccent.gradient, deg: 45 }}
              >
                Pro
              </Text>
              <Badge
                size="sm"
                variant="light"
                color="cyan"
                style={{ visibility: showAnnualSavings ? 'visible' : 'hidden' }}
              >
                Save {annualSavingsPercent}%
              </Badge>
            </Group>
            <Group gap={6} align="baseline">
              {displayedPrice ? (
                <Text fw={700} size="1.75rem" lh={1}>
                  {displayedPrice}
                </Text>
              ) : isLoadingProPrice ? (
                <Skeleton width={64} height={28} />
              ) : null}
              {(displayedPrice || isLoadingProPrice) && (
                <Text size="sm" c="dimmed">
                  / month
                </Text>
              )}
            </Group>
            <Text
              size="xs"
              c="cyan.4"
              style={{
                visibility: billingPeriod === 'annual' && annualMonthlyPrice ? 'visible' : 'hidden',
              }}
            >
              Billed annually
            </Text>
          </Stack>
          <SegmentedControl
            size="xs"
            value={billingPeriod}
            onChange={(value) => {
              const period = value as BillingPeriod;
              trackEvent(AnalyticsEvents.BillingPeriodChange, { period });
              setBillingPeriod(period);
            }}
            data={[
              { label: 'Monthly', value: 'month' },
              { label: 'Annual', value: 'annual' },
            ]}
          />
        </Group>

        <Stack gap="sm">
          {PRO_FEATURES.map((feature) => (
            <FeatureRow key={feature.title} feature={feature} compact={false} />
          ))}
        </Stack>

        {isSignedIn && planId ? (
          <SignedIn>
            <CheckoutButton
              planId={planId}
              planPeriod={billingPeriod}
              for="user"
              onSubscriptionComplete={() => onSubscriptionComplete(billingPeriod)}
            >
              <Button
                size="md"
                fullWidth
                variant="gradient"
                gradient={{ ...proAccent.gradient, deg: 45 }}
                leftSection={<IconSparkles size={18} />}
                onClick={() => {
                  trackEvent(AnalyticsEvents.SubscribeToPro, { period: billingPeriod });
                  onCheckoutOpen();
                }}
              >
                Subscribe to Pro
              </Button>
            </CheckoutButton>
          </SignedIn>
        ) : (
          <Skeleton visible={isLoadingProPrice && !planId}>{subscribeButton}</Skeleton>
        )}

        <Text size="xs" c="dimmed" ta="center">
          Cancel anytime. Your credits renew every month.
        </Text>
      </Stack>
    </Paper>
  );
};

export default ProPlanShowcase;
