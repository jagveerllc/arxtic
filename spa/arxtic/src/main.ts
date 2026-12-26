import { startLanguage } from '@jagveerllc/platform/i18n';
import { startApp } from '@jagveerllc/platform/start';
import type { AppSettings } from './app/core/config';

/** The translations load before the app is imported, so that its words come out translated wherever they are. */
void startApp<AppSettings>(async ({ customization }) => {
  await startLanguage(customization, {
    de: () => import('./locale/messages.de.json'),
    es: () => import('./locale/messages.es.json'),
    fr: () => import('./locale/messages.fr.json'),
  });
  return (await import('./app/app.options')).appOptions();
});
