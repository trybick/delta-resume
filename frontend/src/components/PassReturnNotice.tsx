import { Alert, Button, Stack, Text } from '@mantine/core';
import { SignInButton } from '@clerk/clerk-react';
import type { PassConfirmation } from '../hooks/usePassConfirmation';
import type { PassReturn } from '../lib/passReturnLocation';
import ClerkAuthButton from './ClerkAuthButton';

type PassReturnNoticeProps = {
  result: PassReturn;
  status: PassConfirmation;
  isLoaded: boolean;
  isSignedIn: boolean;
  onRetry: () => void;
  onDismiss: () => void;
  onSeePlans: () => void;
};

const PassReturnNotice = ({
  result,
  status,
  isLoaded,
  isSignedIn,
  onRetry,
  onDismiss,
  onSeePlans,
}: PassReturnNoticeProps) => {
  const alertProps = { withCloseButton: true, onClose: onDismiss, mb: 'lg' } as const;

  if ('cancelled' in result) {
    return (
      <Alert {...alertProps} title="Checkout canceled" color="gray">
        <Stack align="flex-start" gap="xs">
          <Text size="sm">You returned from Stripe without finishing checkout.</Text>
          <Button size="xs" variant="light" onClick={onSeePlans}>
            See plans
          </Button>
        </Stack>
      </Alert>
    );
  }
  if (isLoaded && !isSignedIn) {
    return (
      <Alert {...alertProps} title="Sign in to check your pass" color="cyan">
        <Stack align="flex-start" gap="xs">
          <Text size="sm">Use the same account you used to start checkout.</Text>
          <SignInButton mode="modal">
            <ClerkAuthButton size="xs">Sign in</ClerkAuthButton>
          </SignInButton>
        </Stack>
      </Alert>
    );
  }
  if (!isLoaded || status.kind === 'checking') {
    return (
      <Alert {...alertProps} title="Checking your pass" color="cyan" role="status">
        We’re waiting for confirmation from Stripe. If you paid, don’t start another checkout.
      </Alert>
    );
  }
  if (status.kind === 'confirmed') {
    const expiresAt = new Date(status.expiresAt);
    const date = expiresAt.toLocaleDateString(undefined, { dateStyle: 'medium' });
    return (
      <Alert {...alertProps} title="Pass purchase confirmed" color="teal" role="status">
        {expiresAt.getTime() > Date.now()
          ? `Your pass expires ${date}.`
          : `Your pass expired ${date}.`}
      </Alert>
    );
  }
  return (
    <Alert {...alertProps} title="Pass not confirmed yet" color="orange" role="status">
      <Stack align="flex-start" gap="xs">
        <Text size="sm">
          {status.kind === 'authError'
            ? 'Your account couldn’t be verified. Sign in with the account you used at checkout, then try again.'
            : 'Confirmation may take a little longer. Check that you’re using the account you used at checkout. If you paid, don’t start another checkout.'}
        </Text>
        <Button size="xs" variant="light" onClick={onRetry}>
          Check again
        </Button>
      </Stack>
    </Alert>
  );
};

export default PassReturnNotice;
