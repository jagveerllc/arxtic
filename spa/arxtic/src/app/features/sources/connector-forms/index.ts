import type { Type } from '@angular/core';
import type { ConnectorType } from '@/api/types';
import { ApiFormComponent } from './api-form';
import type { ConnectorForm } from './connector-form';
import { DocumentFormComponent } from './document-form';
import { GenericConnectorFormComponent } from './generic-form';
import { GitHubFormComponent } from './github-form';
import { GoogleDriveFormComponent } from './google-drive-form';
import { InboundEmailFormComponent } from './inbound-email-form';
import { NotionFormComponent } from './notion-form';
import { SlackFormComponent } from './slack-form';
import { NotesFormComponent } from './notes-form';
import { RssFormComponent } from './rss-form';
import { WebPageFormComponent } from './web-page-form';

export type { ConnectorForm, ConnectorFormValue } from './connector-form';

/**
 * The connector forms: one line per connector that needs a form of its own. Every other connector gets the generic
 * form, built from its catalog entry's `fields`. To add one: a component implementing `ConnectorForm` (see
 * `connector-form.ts`) in its own file, and its line here.
 */
export const CONNECTOR_FORMS: Partial<Record<ConnectorType, Type<ConnectorForm>>> = {
  WebPage: WebPageFormComponent,
  GitHub: GitHubFormComponent,
  Rss: RssFormComponent,
  Api: ApiFormComponent,
  Manual: NotesFormComponent,
  StaticDoc: DocumentFormComponent,
  GoogleDrive: GoogleDriveFormComponent,
  Notion: NotionFormComponent,
  Slack: SlackFormComponent,
  InboundEmail: InboundEmailFormComponent,
};

export function connectorForm(type: ConnectorType): Type<ConnectorForm> {
  return CONNECTOR_FORMS[type] ?? GenericConnectorFormComponent;
}
