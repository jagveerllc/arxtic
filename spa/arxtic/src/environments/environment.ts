/**
 * Build-time settings, the same for every build.
 *
 * Deployment settings (auth, feature flags, links) are not build-time:
 * they come from `GET /api/config` at startup. See `core/config`.
 */
export const environment = {
  /** Base path of the backend API, on the SPA's own origin (`ng serve` proxies it: proxy.conf.json). */
  apiUrl: '/api',
};
