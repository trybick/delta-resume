type GtagCommand = 'config' | 'event' | 'js' | 'set';

declare global {
  interface Window {
    dataLayer: unknown[];
    gtag: (command: GtagCommand | 'get', ...args: unknown[]) => void;
  }
}

export type AnalyticsEventParams = Record<string, string | number | boolean>;

export const AnalyticsEvents = {
  UpgradeToProHeader: 'upgrade_to_pro_header',
  SeePlanDetails: 'see_plan_details',
  SignIn: 'sign_in',
  SignUp: 'sign_up',
  UserButtonOpen: 'user_button_open',
  RetryCredits: 'retry_credits',

  ResumeModeSwitch: 'resume_mode_switch',
  DropzoneBrowse: 'dropzone_browse',
  DropzoneDrop: 'dropzone_drop',
  DropzoneReject: 'dropzone_reject',
  RemoveAttachedResume: 'remove_attached_resume',
  PasteResumeText: 'paste_resume_text',
  SelectSavedResume: 'select_saved_resume',
  RenameSavedResume: 'rename_saved_resume',
  ConfirmRenameResume: 'confirm_rename_resume',
  CancelRenameResume: 'cancel_rename_resume',
  DeleteSavedResume: 'delete_saved_resume',
  UpgradeToSaveMore: 'upgrade_to_save_more',

  EditJobDescription: 'edit_job_description',
  ClearJobDescription: 'clear_job_description',

  TailorResumeClick: 'tailor_resume_click',
  GetMoreCredits: 'get_more_credits',

  PreviewExample: 'preview_example',
  DismissExample: 'dismiss_example',
  DismissRateLimit: 'dismiss_rate_limit',
  DismissTailorError: 'dismiss_tailor_error',

  ResultsTabResume: 'results_tab_resume',
  ResultsTabCoverLetter: 'results_tab_cover_letter',
  SummaryToggle: 'summary_toggle',
  GapsToggle: 'gaps_toggle',

  ResumeExportMenuOpen: 'resume_export_menu_open',
  ResumeCopy: 'resume_copy',
  ResumeExport: 'resume_export',
  ShowHiddenLines: 'show_hidden_lines',
  RevertChange: 'revert_change',
  ReapplyChange: 'reapply_change',
  CopyBullet: 'copy_bullet',

  GapsUpgradeClick: 'gaps_upgrade_click',
  AddGapBullet: 'add_gap_bullet',
  RemoveGapBullet: 'remove_gap_bullet',

  CoverLetterUpgradeTeaser: 'cover_letter_upgrade_teaser',
  CoverLetterUpgradeExample: 'cover_letter_upgrade_example',
  CoverLetterRetry: 'cover_letter_retry',
  CoverLetterExportMenuOpen: 'cover_letter_export_menu_open',
  CoverLetterCopy: 'cover_letter_copy',
  CoverLetterExport: 'cover_letter_export',
  CoverLetterSettingsToggle: 'cover_letter_settings_toggle',
  CoverLetterSettingsCancel: 'cover_letter_settings_cancel',
  CoverLetterSettingsSave: 'cover_letter_settings_save',
  EditCandidateName: 'edit_candidate_name',

  LandingUpgradeClick: 'landing_upgrade_click',
  LandingPrivacyPolicy: 'landing_privacy_policy',
  LandingStripToggle: 'landing_strip_toggle',
  LandingView: 'landing_view',
  LandingCta: 'landing_cta',
  LandingFaqToggle: 'landing_faq_toggle',
  HeaderLogoHome: 'header_logo_home',

  PaywallClose: 'paywall_close',
  BillingPeriodChange: 'billing_period_change',
  SubscribeToPro: 'subscribe_to_pro',
  PaywallSignUpAction: 'paywall_signup_action',

  TermsOfService: 'terms_of_service',
  PrivacyPolicy: 'privacy_policy',
  CloseLegalModal: 'close_legal_modal',
  SupportEmailClick: 'support_email_click',

  ErrorReload: 'error_reload',

  TailorResume: 'tailor_resume',
  TailorFailure: 'tailor_failure',
  CoverLetterSuccess: 'cover_letter_success',
  CoverLetterFailure: 'cover_letter_failure',
  PaywallOpened: 'paywall_opened',
  SubscriptionComplete: 'subscription_complete',
  FileParseSuccess: 'file_parse_success',
  FileParseFailure: 'file_parse_failure',
  ExportSuccess: 'export_success',
  ExportFailure: 'export_failure',
  PdfUnavailable: 'pdf_unavailable',
  CopySuccess: 'copy_success',
  CopyFailure: 'copy_failure',
  SignupBannerShown: 'signup_banner_shown',
  SignupBannerClick: 'signup_banner_click',
  SignupBannerDismiss: 'signup_banner_dismiss',
  ExportGateShown: 'export_gate_shown',
  RunsListOpen: 'runs_list_open',
  RunReopen: 'run_reopen',
  RunDelete: 'run_delete',
  RunClaimed: 'run_claimed',
  CreditsExhausted: 'credits_exhausted',
} as const;

export type AnalyticsEventName = (typeof AnalyticsEvents)[keyof typeof AnalyticsEvents];

let measurementId: string | null = null;

export const initAnalytics = (id: string) => {
  if (measurementId) return;

  measurementId = id;
  window.dataLayer = window.dataLayer ?? [];
  window.gtag = function gtag(..._args: unknown[]) {
    window.dataLayer.push(arguments);
  };

  window.gtag('js', new Date());
  window.gtag('config', id);

  const script = document.createElement('script');
  script.async = true;
  script.src = `https://www.googletagmanager.com/gtag/js?id=${id}`;
  document.head.appendChild(script);
};

export const trackEvent = (
  name: AnalyticsEventName | (string & {}),
  params?: AnalyticsEventParams,
): boolean => {
  if (!measurementId) return false;
  window.gtag('event', name, params);
  return true;
};

export type GaAttribution = {
  clientId?: string;
  sessionId?: string;
};

const readGtagField = (field: 'client_id' | 'session_id'): Promise<string | undefined> => {
  const id = measurementId;
  if (!id || typeof window.gtag !== 'function') return Promise.resolve(undefined);

  return new Promise((resolve) => {
    const timer = window.setTimeout(() => resolve(undefined), 350);
    const finish = (value: unknown) => {
      window.clearTimeout(timer);
      const pattern = field === 'client_id' ? /^\d{1,20}\.\d{1,20}$/ : /^\d{1,20}$/;
      resolve(typeof value === 'string' && pattern.test(value) ? value : undefined);
    };
    try {
      window.gtag('get', id, field, finish);
    } catch {
      finish(undefined);
    }
  });
};

export const getGaAttribution = async (): Promise<GaAttribution> => {
  const [clientId, sessionId] = await Promise.all([
    readGtagField('client_id'),
    readGtagField('session_id'),
  ]);
  return { clientId, sessionId };
};

export const createDebouncedTracker = (name: AnalyticsEventName, waitMs = 1000) => {
  let timer: number | null = null;

  return (params?: AnalyticsEventParams) => {
    if (timer !== null) window.clearTimeout(timer);
    timer = window.setTimeout(() => {
      trackEvent(name, params);
      timer = null;
    }, waitMs);
  };
};
