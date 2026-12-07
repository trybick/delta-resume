import {
  Badge,
  Box,
  Button,
  Group,
  Skeleton,
  Stack,
  Text,
  Title,
  Tooltip,
  UnstyledButton,
} from '@mantine/core';
import { SignInButton, SignedIn, SignedOut, UserButton } from '@clerk/clerk-react';
import { IconCoins, IconCrown, IconFolderOpen, IconLogin2, IconUser } from '@tabler/icons-react';
import ClerkAuthButton from './ClerkAuthButton';
import DeltaLogo from './DeltaLogo';
import UpgradeHoverCard from './UpgradeHoverCard';
import { AnalyticsEvents, trackEvent } from '../lib/analytics';
import { proAccent } from '../lib/proAccent';
import { appTheme, spaceGroteskStack } from '../lib/theme';

type AppHeaderProps = {
  creditsLabel: string | null;
  creditsRemaining: number | null;
  packRemaining: number;
  creditsResetsAt: string | null;
  outOfCredits: boolean;
  lowCredits: boolean;
  isProPlan: boolean;
  planLoaded: boolean;
  isLoadingCredits: boolean;
  creditsError: boolean;
  showUpgradeCta: boolean;
  showCreditsBadge: boolean;
  onUpgradeClick: () => void;
  onRetryCredits: () => void;
  onHomeClick: () => void;
  onApplicationsClick: () => void;
  onSignInClick?: () => void;
  onTryFreeClick?: () => void;
  applicationsCount: number | null;
};

const formatCreditsResetAt = (resetsAt: string): string =>
  new Date(resetsAt).toLocaleDateString(undefined, {
    month: 'short',
    day: 'numeric',
    year: 'numeric',
    timeZone: 'UTC',
  });

const AppHeader = ({
  creditsLabel,
  creditsRemaining,
  packRemaining,
  creditsResetsAt,
  outOfCredits,
  lowCredits,
  isProPlan,
  planLoaded,
  isLoadingCredits,
  creditsError,
  showUpgradeCta,
  showCreditsBadge,
  onUpgradeClick,
  onRetryCredits,
  onHomeClick,
  onApplicationsClick,
  onSignInClick,
  onTryFreeClick,
  applicationsCount,
}: AppHeaderProps) => {
  const isLandingHeader = onTryFreeClick !== undefined;

  const handleSignInClick = () => {
    onSignInClick?.();
    trackEvent(AnalyticsEvents.SignIn);
  };

  const signInButtonProps = isLandingHeader
    ? { variant: 'subtle', color: 'gray' }
    : { variant: 'light', style: { border: '1px solid rgba(34, 184, 207, 0.35)' } };

  const tryFreeButton = isLandingHeader && (
    <Button
      size="xs"
      className="tailor-button"
      styles={{ label: { whiteSpace: 'nowrap' } }}
      onClick={onTryFreeClick}
    >
      <SignedOut>Try it free</SignedOut>
      <SignedIn>Open app</SignedIn>
    </Button>
  );

  const handleRetryCreditsClick = () => {
    trackEvent(AnalyticsEvents.RetryCredits, { source: 'header' });
    onRetryCredits();
  };

  const handleUpgradeClick = () => {
    trackEvent(AnalyticsEvents.UpgradeToProHeader);
    onUpgradeClick();
  };

  const handleHomeClick = (event: React.MouseEvent<HTMLElement>) => {
    event.preventDefault();
    trackEvent(AnalyticsEvents.HeaderLogoHome);
    onHomeClick();
  };

  const mobileUpgradeLabel =
    creditsRemaining === null ? 'Get Pro' : `${creditsRemaining} left · Get Pro`;

  const proCreditsLabel =
    creditsRemaining === null
      ? 'Pro'
      : `Pro · ${creditsRemaining} ${creditsRemaining === 1 ? 'run' : 'runs'}`;
  const compactProCreditsLabel = creditsRemaining === null ? 'Pro' : `Pro · ${creditsRemaining}`;

  const includedRemaining =
    creditsRemaining === null ? null : Math.max(0, creditsRemaining - packRemaining);
  const splitTooltip =
    packRemaining > 0 && includedRemaining !== null
      ? `${includedRemaining} included, ${packRemaining} from packs. One tailor uses one run.`
      : null;
  const freeCreditsTooltip =
    splitTooltip ?? `${creditsLabel} remaining. One run is used when tailoring starts.`;
  const proCreditsTooltip =
    splitTooltip !== null
      ? creditsResetsAt === null
        ? splitTooltip
        : `${splitTooltip} Resets ${formatCreditsResetAt(creditsResetsAt)}.`
      : creditsResetsAt === null
        ? 'One tailor uses one run.'
        : `One tailor uses one run. Resets ${formatCreditsResetAt(creditsResetsAt)}.`;

  const proCreditsBadge = (label: string, compact: boolean) => (
    <Tooltip label={proCreditsTooltip}>
      <Badge
        size={compact ? 'md' : 'lg'}
        variant="gradient"
        gradient={{ ...proAccent.gradient, deg: 45 }}
        leftSection={<IconCrown size={14} />}
        styles={{ label: { whiteSpace: 'nowrap' } }}
      >
        {label}
      </Badge>
    </Tooltip>
  );

  return (
    <Box
      component="header"
      py="sm"
      px={{ base: 'sm', sm: 'xl' }}
      style={{
        position: 'sticky',
        top: 0,
        zIndex: 100,
        borderBottom: '1px solid var(--mantine-color-dark-4)',
        backgroundColor: 'color-mix(in srgb, var(--mantine-color-dark-7) 82%, transparent)',
        backdropFilter: 'blur(12px)',
        WebkitBackdropFilter: 'blur(12px)',
      }}
    >
      <Group justify="space-between" wrap="nowrap" gap="sm">
        <a
          href="/"
          aria-label="Delta Resume home"
          onClick={handleHomeClick}
          style={{ minWidth: 0, textDecoration: 'none', color: 'inherit' }}
        >
          <Group gap={6} align="center" wrap="nowrap" style={{ minWidth: 0 }}>
            <Box visibleFrom="sm" lh={0}>
              <DeltaLogo size={28} />
            </Box>
            <Box hiddenFrom="sm" lh={0}>
              <DeltaLogo size={22} />
            </Box>
            <Stack gap={2} style={{ minWidth: 0 }}>
              <Title
                order={1}
                fz={{ base: 'clamp(0.95rem, 4.8vw, 1.125rem)', sm: 'h3' }}
                lh={1.2}
                style={{
                  fontFamily: spaceGroteskStack,
                  letterSpacing: '-0.02em',
                  whiteSpace: 'nowrap',
                  overflow: 'hidden',
                  textOverflow: 'ellipsis',
                }}
              >
                <Text span inherit variant="gradient" gradient={{ ...appTheme.gradient, deg: 45 }}>
                  Delta
                </Text>{' '}
                <Text span inherit fw={400} c="gray.3">
                  Resume
                </Text>
              </Title>
            </Stack>
          </Group>
        </a>
        <Group gap="xs" justify="flex-end" align="center" visibleFrom="sm">
          <SignedIn>
            <Button
              size="xs"
              variant="subtle"
              color="gray"
              leftSection={<IconFolderOpen size={14} />}
              onClick={onApplicationsClick}
            >
              Applications
              {applicationsCount !== null ? ` (${applicationsCount})` : ''}
            </Button>
          </SignedIn>
          {planLoaded && isProPlan && proCreditsBadge(proCreditsLabel, false)}
          {showCreditsBadge && creditsLabel && (
            <Tooltip label={freeCreditsTooltip}>
              <Badge
                size="lg"
                variant="light"
                color={outOfCredits ? 'red' : lowCredits ? 'orange' : undefined}
                leftSection={<IconCoins size={14} />}
              >
                {creditsLabel}
              </Badge>
            </Tooltip>
          )}
          {showCreditsBadge && !creditsLabel && !isProPlan && isLoadingCredits && (
            <Skeleton width={110} height={26} radius="xl" />
          )}
          {showCreditsBadge && !creditsLabel && !isProPlan && creditsError && !isLoadingCredits && (
            <Badge
              size="lg"
              variant="light"
              color="red"
              style={{ cursor: 'pointer' }}
              onClick={handleRetryCreditsClick}
            >
              Runs unavailable · Retry
            </Badge>
          )}
          {planLoaded && !isProPlan && showUpgradeCta && (
            <UpgradeHoverCard onUpgradeClick={onUpgradeClick} />
          )}
          <SignedOut>
            <SignInButton mode="modal">
              <ClerkAuthButton
                size="xs"
                {...signInButtonProps}
                leftSection={<IconLogin2 size={14} />}
                onClick={handleSignInClick}
              >
                Sign in
              </ClerkAuthButton>
            </SignInButton>
          </SignedOut>
          {tryFreeButton}
          <SignedIn>
            <Box
              component="span"
              display="inline-flex"
              style={{ alignItems: 'center', lineHeight: 0 }}
              onClick={() => trackEvent(AnalyticsEvents.UserButtonOpen)}
            >
              <UserButton />
            </Box>
          </SignedIn>
        </Group>
        <Group
          gap="xs"
          justify="flex-end"
          wrap="nowrap"
          align="center"
          hiddenFrom="sm"
          style={{ flexShrink: 0 }}
        >
          <SignedIn>
            <UnstyledButton
              aria-label={
                applicationsCount !== null ? `Applications (${applicationsCount})` : 'Applications'
              }
              onClick={onApplicationsClick}
              style={{ display: 'inline-flex', alignItems: 'center' }}
            >
              <IconFolderOpen size={18} />
            </UnstyledButton>
          </SignedIn>
          {showCreditsBadge && !planLoaded && isLoadingCredits && (
            <Skeleton width={110} height={30} radius="xl" />
          )}
          {showCreditsBadge && !creditsLabel && !isProPlan && creditsError && !isLoadingCredits && (
            <Badge
              size="lg"
              variant="light"
              color="red"
              style={{ cursor: 'pointer' }}
              onClick={handleRetryCreditsClick}
            >
              Retry runs
            </Badge>
          )}
          {showCreditsBadge &&
            planLoaded &&
            isProPlan &&
            proCreditsBadge(compactProCreditsLabel, true)}
          {planLoaded && !isProPlan && showUpgradeCta && (
            <Button
              size="xs"
              variant="gradient"
              gradient={{ ...proAccent.gradient, deg: 45 }}
              styles={{ label: { whiteSpace: 'nowrap' } }}
              onClick={handleUpgradeClick}
            >
              {mobileUpgradeLabel}
            </Button>
          )}
          {showCreditsBadge && planLoaded && !isProPlan && !showUpgradeCta && creditsLabel && (
            <Tooltip label={freeCreditsTooltip}>
              <Badge
                size="lg"
                variant="light"
                color={outOfCredits ? 'red' : lowCredits ? 'orange' : undefined}
                leftSection={<IconCoins size={14} />}
                styles={{ label: { whiteSpace: 'nowrap' } }}
              >
                {creditsLabel}
              </Badge>
            </Tooltip>
          )}
          <SignedOut>
            <SignInButton mode="modal">
              {showCreditsBadge ? (
                <ClerkAuthButton
                  size="xs"
                  variant="light"
                  px={8}
                  aria-label="Sign in"
                  style={{ border: '1px solid rgba(34, 184, 207, 0.35)' }}
                  onClick={handleSignInClick}
                >
                  <IconUser size={16} />
                </ClerkAuthButton>
              ) : (
                <ClerkAuthButton
                  size="xs"
                  {...signInButtonProps}
                  px={isLandingHeader ? 6 : undefined}
                  styles={{ label: { whiteSpace: 'nowrap' } }}
                  onClick={handleSignInClick}
                >
                  Sign in
                </ClerkAuthButton>
              )}
            </SignInButton>
          </SignedOut>
          {tryFreeButton}
          <SignedIn>
            <Box
              component="span"
              display="inline-flex"
              style={{ alignItems: 'center', lineHeight: 0 }}
              onClick={() => trackEvent(AnalyticsEvents.UserButtonOpen)}
            >
              <UserButton />
            </Box>
          </SignedIn>
        </Group>
      </Group>
    </Box>
  );
};

export default AppHeader;
