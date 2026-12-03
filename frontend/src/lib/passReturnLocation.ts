const STATE_KEY = 'deltaResumePassReturn';

export type PassReturn = { sessionId: string } | { cancelled: true };

export const readPassReturn = (): PassReturn | null => {
  const url = new URL(window.location.href);
  if (url.pathname !== '/app') return null;

  if (url.searchParams.has('pass_session') || url.searchParams.has('pass_cancel')) {
    const sessionId = url.searchParams.get('pass_session');
    const cancelled = url.searchParams.get('pass_cancel') === '1';
    const result = sessionId ? { sessionId } : cancelled ? { cancelled: true as const } : null;
    url.searchParams.delete('pass_session');
    url.searchParams.delete('pass_cancel');
    // Keep the result with this history entry for refresh and Back/Forward without
    // putting a Stripe session ID into analytics or other page URLs.
    window.history.replaceState({ ...window.history.state, [STATE_KEY]: result }, '', url);
    return result;
  }

  return (window.history.state?.[STATE_KEY] as PassReturn | undefined) ?? null;
};

export const clearPassReturn = () => {
  const state = { ...window.history.state };
  delete state[STATE_KEY];
  window.history.replaceState(state, '', window.location.href);
};

export const passReturnStateForNavigation = (destination: string): object | null => {
  if (new URL(destination, window.location.href).pathname !== '/app') return null;
  const result = readPassReturn();
  return result ? { [STATE_KEY]: result } : null;
};

// Capture the return before Sentry or GA start reading the page URL.
readPassReturn();
