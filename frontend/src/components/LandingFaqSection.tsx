import { Accordion, Anchor, Stack, Text, Title } from '@mantine/core';
import type { ReactNode } from 'react';
import { AnalyticsEvents, trackEvent } from '../lib/analytics';
import { PACK_PRICE_LABEL, PACK_RUNS } from '../lib/constants';

type FaqItem = {
  question: string;
  answer: ReactNode;
};

const FAQ_ITEMS: FaqItem[] = [
  {
    question: 'Why not just paste my resume into ChatGPT?',
    answer: (
      <>
        ChatGPT hands back a rewritten wall of text. Delta Resume shows every edit as a diff, keeps
        your Word formatting, and asks for your approval on every word.{' '}
        <Anchor href="#why-not-chatgpt">See the comparison above.</Anchor>
      </>
    ),
  },
  {
    question: 'Will the rewrites sound like me?',
    answer:
      'You have the final say on every word. Each rewrite is shown as an inline diff. Keep it or revert it with one click. Nothing changes unless you approve it, so your resume stays in your voice.',
  },
  {
    question: 'Is my resume stored or used to train AI?',
    answer:
      'Guest runs are processed in memory and discarded as soon as your suggestions are ready. They are never stored and never used to train AI models. With an account, your resume, results, and cover letter are saved in Your applications, and you can delete them anytime.',
  },
  {
    question: 'What can I upload, and what can I export?',
    answer:
      'Upload a .docx or .pdf, or paste plain text. Copy is always available. Create a free account to export as DOCX or PDF, either in your original Word formatting (when you upload a .docx) or on a clean template, with an option to fit it to one page.',
  },
  {
    question: 'Do I need an account to try it?',
    answer:
      'No. You get one free tailor run the moment you open the app. Paste your resume and a job post and you\u2019ll see suggested rewrites in seconds. Create a free account for more runs and export. No card required.',
  },
  {
    question: 'Does the free plan include cover letters?',
    answer:
      'Yes. Every tailor run writes a matching cover letter from the same resume and job post. Pro lets you choose the length and tone.',
  },
  {
    question: 'Can I buy more runs without a subscription?',
    answer:
      `Yes. When your free runs are gone, the app offers ${PACK_RUNS} more runs for ${PACK_PRICE_LABEL} once. Pack runs never expire and keep the same features as a free account, including your last three applications. Pro is $19/month for 100 runs, the full requirements list, draft bullets, cover letter controls, and full history.`,
  },
];

const LandingFaqSection = () => {
  const handleAccordionChange = (value: string | null) => {
    if (!value) return;
    trackEvent(AnalyticsEvents.LandingFaqToggle, { question: value });
  };

  return (
    <Stack gap="xl" align="center">
      <Stack gap={4} align="center">
        <Title order={2} ta="center">
          Frequently asked questions
        </Title>
        <Text size="sm" c="dimmed" ta="center" maw={520}>
          The short answers to the things people check before pasting their resume.
        </Text>
      </Stack>
      <Accordion
        variant="separated"
        radius="md"
        w="100%"
        maw={720}
        onChange={handleAccordionChange}
      >
        {FAQ_ITEMS.map((item) => (
          <Accordion.Item key={item.question} value={item.question}>
            <Accordion.Control>
              <Text size="sm" fw={600}>
                {item.question}
              </Text>
            </Accordion.Control>
            <Accordion.Panel>
              <Text size="sm" c="dimmed" lh={1.6}>
                {item.answer}
              </Text>
            </Accordion.Panel>
          </Accordion.Item>
        ))}
      </Accordion>
    </Stack>
  );
};

export default LandingFaqSection;
