import { Component } from '@angular/core';
import { ConnectPage as SharedConnectPage } from '@jagveerllc/platform/shell';

/** `/connect`: what an assistant can do in Arxtic. The steps are the same in every app. */
@Component({
  selector: 'app-connect',
  imports: [SharedConnectPage],
  template: `
    <app-connect-page
      subtitle="Read, draft and edit documents from your own assistant."
      i18n-subtitle
      access="Your assistant can read documents in the projects you can access. Only connect if you can share their contents."
      i18n-access
      permissions="Allow comments, suggestions, direct edits or source management separately. Direct edits let your assistant create projects and documents."
      i18n-permissions
      example="Find the latest release notes and draft a new document that summarizes the changes."
      i18n-example
    />
  `,
})
export class ConnectPage {}
