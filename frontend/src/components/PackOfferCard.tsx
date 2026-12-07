import { Badge, Button, Group, List, Paper, Stack, Text, ThemeIcon } from '@mantine/core';
import { IconCheck } from '@tabler/icons-react';
import { PACK_PRICE_LABEL, PACK_RUNS } from '../lib/constants';

type PackOfferCardProps = {
  variant: 'paywall' | 'landing';
  isPro?: boolean;
  onBuy?: () => void;
  isBuying?: boolean;
};

const PackOfferCard = ({ variant, isPro, onBuy, isBuying = false }: PackOfferCardProps) => {
  const sameFeatures =
    variant === 'paywall'
      ? 'Same features as your free account'
      : 'Same features as the free account';

  return (
    <Paper p="lg" radius="lg" withBorder h="100%">
      <Stack gap="md" h="100%">
        <Group justify="space-between" align="flex-start" wrap="nowrap">
          <Text fw={700} size="xl">
            {PACK_RUNS} runs
          </Text>
          {variant === 'landing' && (
            <Badge size="sm" variant="light" color="cyan">
              No subscription
            </Badge>
          )}
        </Group>
        <Stack gap={4}>
          <Group gap={6} align="baseline">
            <Text fw={700} size="1.75rem" lh={1}>
              {PACK_PRICE_LABEL}
            </Text>
            <Text size="sm" c="dimmed">
              one-time
            </Text>
          </Group>
          <Text size="xs" c="cyan.4">
            {variant === 'landing' ? 'Pay once, buy again anytime' : 'Pay once, no subscription'}
          </Text>
        </Stack>
        <List
          spacing="xs"
          size="sm"
          icon={
            <ThemeIcon size={20} radius="xl" variant="light" color="teal">
              <IconCheck size={12} />
            </ThemeIcon>
          }
        >
          <List.Item>{PACK_RUNS} tailored resumes, each with a cover letter</List.Item>
          <List.Item>Runs never expire</List.Item>
          {!isPro && <List.Item>{sameFeatures}</List.Item>}
        </List>
        {variant === 'paywall' ? (
          <Button
            size="md"
            fullWidth
            mt="auto"
            className="tailor-button"
            loading={isBuying}
            onClick={onBuy}
          >
            Get {PACK_RUNS} runs
          </Button>
        ) : (
          <Text size="xs" c="dimmed" ta="center" mt="auto">
            Offered in the app when your free runs are gone
          </Text>
        )}
      </Stack>
    </Paper>
  );
};

export default PackOfferCard;
