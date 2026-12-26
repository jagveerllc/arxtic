import { platformConfigToken } from '@jagveerllc/platform/config';
import type { AiModel } from '@jagveerllc/platform/shell';
import type { ConnectorType } from '@/api/types';

export { PageThemeService, pageTheme, type PageTheme } from './page-theme';

/** `settings` of `GET /api/config`: what this server has turned on. A workspace's plan can still lack it. */
export interface AppSettings {
  /** The models people may choose (C51), the default first. None: AI is off. */
  ai: { models: readonly AiModel[] };
  assistant: boolean;
  /** Ask your workspace (C49). */
  answers: boolean;
  /** Sources may have hooks (C34). */
  hooks: boolean;
  /** The kinds of source that are set up (C31.4), and whether projects can install the server's GitHub App. */
  connectors: { available: readonly ConnectorType[]; githubApp: boolean };
}

export const APP_CONFIG = platformConfigToken<AppSettings>();
