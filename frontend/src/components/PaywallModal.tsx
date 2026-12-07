import { useEffect, useRef, useState } from 'react';
import {
  FocusTrap,
  List,
  Modal,
  Paper,
  SimpleGrid,
  Stack,
  Text,
  ThemeIcon,
  Title,
} from '@mantine/core';
import { SignUp, useAuth, useUser } from '@clerk/clerk-react';
import { IconCheck } from '@tabler/icons-react';
import { AnalyticsEvents, trackEvent } from '../lib/analytics';
import { createPackCheckout } from '../lib/api';
import { extraFreeRunsAfterSignup, moreFreeRunsPhrase } from '../lib/constants';
import { writePackCheckoutStash } from '../lib/packCheckoutStash';
import type { PaywallReason } from '../lib/types';
import PackOfferCard from './PackOfferCard';
import ProFeatureList from './ProFeatureList';
import ProPlanShowcase from './ProPlanShowcase';

const embeddedSignUpAppearance = {
  elements: {
    rootBox: { width: '100%' },
    cardBox: {
      width: '100%',
      border: 'none',
      boxShadow: 'none',
      background: 'transparent',
      overflow: 'visible',
    },
    card: {
      padding: 0,
      margin: 0,
      boxShadow: 'none',
      border: 'none',
      background: 'transparent',
    },
    header: { display: 'none' },
    footer: { background: 'none' },
    footerItem: { background: 'none' },
    socialButtonsBlockButton: {
      minHeight: '3.25rem',
      fontSize: '1rem',
      fontWeight: 600,
      paddingTop: '0.85rem',
      paddingBottom: '0.85rem',
    },
    socialButtonsBlockButtonText: {
      fontSize: '1rem',
      fontWeight: 600,
    },
    socialButtonsProviderIcon: {
      width: '1.35rem',
      height: '1.35rem',
    },
  },
} as const;

type PaywallModalProps = {
  opened: boolean;
  reason: PaywallReason;
  freeCreditTotal: number | null;
  resumeText: string;
  jobDescription: string;
  resumeName: string;
  creditsResetsAt: string | null;
  onClose: () => void;
  onSubscriptionChange: () => void;
};

const formatResetDate = (resetsAt: string): string =>
  new Date(resetsAt).toLocaleDateString(undefined, {
    month: 'short',
    day: 'numeric',
    year: 'numeric',
    timeZone: 'UTC',
  });

const PaywallModal = ({
  opened,
  reason,
  freeCreditTotal,
  resumeText,
  jobDescription,
  resumeName,
  creditsResetsAt,
  onClose,
  onSubscriptionChange,
}: PaywallModalProps) => {
  const { isSignedIn } = useUser();
  const { has } = useAuth();
  const wasSignedOutRef = useRef(false);
  const [isBuyingPack, setIsBuyingPack] = useState(false);
  const [packCheckoutError, setPackCheckoutError] = useState<string | null>(null);

  const hasProPlan = has?.({ plan: 'pro' }) ?? false;

  useEffect(() => {
    if (!opened) {
      wasSignedOutRef.current = false;
      return;
    }
    if (!isSignedIn) {
      wasSignedOutRef.current = true;
      return;
    }
    if (wasSignedOutRef.current) {
      trackEvent(AnalyticsEvents.PaywallSignUpAction, { reason });
      wasSignedOutRef.current = false;
    }
  }, [opened, isSignedIn, reason]);

  useEffect(() => {
    if (!opened) return;
    onSubscriptionChange();
  }, [opened, isSignedIn, hasProPlan, onSubscriptionChange]);

  useEffect(() => {
    if (opened && hasProPlan) onClose();
  }, [opened, hasProPlan, onClose]);

  if (hasProPlan) return null;

  const extraFreeRuns =
    freeCreditTotal !== null ? extraFreeRunsAfterSignup(freeCreditTotal) : null;
  const extraRunsPhrase =
    extraFreeRuns === null ? 'more runs' : moreFreeRunsPhrase(extraFreeRuns);

  const signedInTitle =
    reason === 'savedLimit'
      ? 'Upgrade to save more resumes'
      : reason === 'coverLetter'
        ? 'Upgrade to customize cover letters'
        : reason === 'gaps'
          ? 'Upgrade to unlock missing requirements'
          : reason === 'upgrade'
            ? 'Upgrade to Pro'
            : 'Keep tailoring';
  const signedInHeading =
    reason === 'savedLimit'
      ? 'You\u2019ve reached your saved resume limit'
      : reason === 'coverLetter'
        ? 'Cover letter length and tone are a Pro feature'
        : reason === 'gaps'
          ? 'See exactly what the job asks for that you\u2019re missing'
          : reason === 'upgrade'
            ? 'Never send an untailored resume again'
            : hasProPlan
              ? 'You\u2019ve used this month\u2019s Pro runs'
              : freeCreditTotal !== null
                ? `You\u2019ve used your ${freeCreditTotal} free ${freeCreditTotal === 1 ? 'run' : 'runs'}`
                : 'You\u2019re out of runs';
  const signedInDescription =
    reason === 'savedLimit'
      ? 'Go Pro to save up to 10 resumes and keep every application in one place.'
      : reason === 'coverLetter'
        ? 'Go Pro to pick the length and tone of every cover letter.'
        : reason === 'gaps'
          ? 'Pro shows the full requirements list, not just the first gap, plus a ready-to-edit bullet for each.'
          : reason === 'upgrade'
            ? 'Tailor every application, fill every gap, and keep your full history.'
            : hasProPlan
              ? creditsResetsAt
                ? `Your allowance resets ${formatResetDate(creditsResetsAt)}.`
                : 'Your allowance resets with your billing period.'
              : 'Your resume and job post are kept while you check out.';
  const signedOutHeading =
    reason === 'savedLimit'
      ? 'Save more resumes with Pro'
      : reason === 'coverLetter'
        ? 'Customize cover letters with Pro'
        : reason === 'gaps'
          ? 'See missing requirements with Pro'
          : reason === 'upgrade'
            ? 'Go Pro with Delta Resume'
            : reason === 'credits'
              ? 'You\u2019ve used your free run'
              : reason === 'export'
                ? 'Export as DOCX or PDF with a free account'
                : reason === 'signUp'
                  ? 'Create a free account'
                  : null;
  const signedOutDescription =
    reason === 'savedLimit'
      ? 'Create a free account and upgrade to Pro to save up to 10 resumes.'
      : reason === 'coverLetter'
        ? 'Create a free account and upgrade to Pro to pick the length and tone of every cover letter.'
        : reason === 'gaps'
          ? 'Create a free account and upgrade to Pro to see every job requirement your resume doesn\u2019t cover yet.'
          : reason === 'upgrade'
            ? 'Sign in to continue \u2014 it takes seconds with Google.'
            : reason === 'credits'
              ? `Create a free account for ${extraRunsPhrase} and DOCX or PDF export.`
              : reason === 'export'
                ? 'Export as DOCX or PDF with a free account.'
                : reason === 'signUp'
                  ? `Want ${extraRunsPhrase}? Create a free account. This result is saved to Your applications and you can export it as DOCX or PDF.`
                  : null;
  const showFreeAccountBenefits =
    reason === 'signUp' || reason === 'export' || reason === 'credits';
  const freeAccountBenefits = [
    extraRunsPhrase,
    'Saved history in Your applications',
    'DOCX and PDF export',
  ];

  const handleSubscriptionComplete = () => {
    trackEvent(AnalyticsEvents.SubscriptionComplete, { reason });
    onSubscriptionChange();
    onClose();
  };

  const handleGetPack = async () => {
    setPackCheckoutError(null);
    setIsBuyingPack(true);
    writePackCheckoutStash({ resumeText, jobDescription, resumeName });
    try {
      const { url } = await createPackCheckout();
      window.location.assign(url);
    } catch {
      setIsBuyingPack(false);
      setPackCheckoutError("Couldn't start checkout. Try again.");
    }
  };

  const showPackOffer = isSignedIn && reason === 'credits';

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={showPackOffer ? 'lg' : 'md'}
      centered
      withCloseButton
      radius="lg"
      overlayProps={{ backgroundOpacity: 0.6, blur: 3 }}
      title={<Text fw={600}>{isSignedIn ? signedInTitle : 'Create your account'}</Text>}
    >
      <FocusTrap.InitialFocus />
      {isSignedIn ? (
        <Stack gap="md">
          <div>
            <Title order={4}>{signedInHeading}</Title>
            <Text size="sm" c="dimmed">
              {signedInDescription}
            </Text>
          </div>
          {showPackOffer ? (
            <>
              <SimpleGrid cols={{ base: 1, sm: hasProPlan ? 1 : 2 }} spacing="md">
                <PackOfferCard
                  variant="paywall"
                  isBuying={isBuyingPack}
                  onBuy={() => void handleGetPack()}
                />
                {!hasProPlan && (
                  <ProPlanShowcase
                    size="lg"
                    onCheckoutOpen={onClose}
                    onSubscriptionComplete={handleSubscriptionComplete}
                  />
                )}
              </SimpleGrid>
              {packCheckoutError && (
                <Text size="sm" c="red" ta="center">
                  {packCheckoutError}
                </Text>
              )}
              {!hasProPlan && (
                <Text size="xs" c="dimmed" ta="center">
                  Unused pack runs stay on your account if you go Pro later.
                </Text>
              )}
            </>
          ) : (
            <ProPlanShowcase
              onCheckoutOpen={onClose}
              onSubscriptionComplete={handleSubscriptionComplete}
            />
          )}
        </Stack>
      ) : (
        <Stack gap="md" align="center">
          {signedOutHeading && signedOutDescription && (
            <Stack gap={4} align="center">
              <Title order={4}>{signedOutHeading}</Title>
              <Text size="sm" c="dimmed" ta="center">
                {signedOutDescription}
              </Text>
            </Stack>
          )}
          <Paper
            p="md"
            radius="md"
            w="100%"
            style={{
              border: '1px solid var(--mantine-color-cyan-9)',
              background:
                'linear-gradient(160deg, rgba(34, 184, 207, 0.1) 0%, rgba(34, 139, 230, 0.04) 65%, transparent 100%)',
            }}
          >
            <Stack gap="sm">
              <Text
                size="xs"
                fw={700}
                c="cyan.4"
                tt="uppercase"
                style={{ letterSpacing: '0.06em' }}
              >
                {showFreeAccountBenefits ? 'With a free account' : 'Everything included with Pro'}
              </Text>
              {showFreeAccountBenefits ? (
                <List
                  spacing="xs"
                  size="sm"
                  icon={
                    <ThemeIcon size={20} radius="xl" variant="light" color="teal">
                      <IconCheck size={12} />
                    </ThemeIcon>
                  }
                >
                  {freeAccountBenefits.map((benefit) => (
                    <List.Item key={benefit}>{benefit}</List.Item>
                  ))}
                </List>
              ) : (
                <ProFeatureList columns={{ base: 1, xs: 2 }} />
              )}
            </Stack>
          </Paper>
          <SignUp routing="hash" appearance={embeddedSignUpAppearance} />
        </Stack>
      )}
    </Modal>
  );
};

export default PaywallModal;
