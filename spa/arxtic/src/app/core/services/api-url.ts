import { HttpContext } from '@angular/common/http';
import { inlineErrors } from '@jagveerllc/platform/http';
import { environment } from '../../../environments/environment';

/**
 * `/api/workspaces/{slug}`, where every workspace route starts. Throws without a workspace: there is nothing to
 * ask for, and the caller's page isn't showing one.
 */
export function workspaceApiUrl(slug: string | null | undefined): string {
  if (!slug) {
    throw new Error('No current workspace');
  }
  return `${environment.apiUrl}/workspaces/${encodeURIComponent(slug)}`;
}

/** A call a page makes on its own (polling, a first load it shows in place). */
export interface QuietOption {
  /** No error toast: the caller keeps what it shows, or says so in place. */
  quiet?: boolean;
}

/** For a request whose failure the page shows in place (a list that couldn't load, a lookup): no error toast. */
export function quiet(): HttpContext {
  return inlineErrors().context;
}

export function quietIf(options?: QuietOption): HttpContext | undefined {
  return options?.quiet ? quiet() : undefined;
}

/** The query parameters that were given: what is empty, zero or false is left out of the URL. */
export function given(params: object): Record<string, string> {
  return Object.fromEntries(
    Object.entries(params)
      .filter(([, value]) => value)
      .map(([key, value]) => [key, String(value)])
  );
}
