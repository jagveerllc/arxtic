import { InjectionToken, type WritableSignal } from '@angular/core';

/**
 * Whether the document can be edited right now, for the node views. The editor page provides it and keeps it
 * current: it's false until the first sync, and turns false when the server makes the connection read-only.
 * `editor.isEditable` alone isn't a signal, so a view reading it once would keep its edit controls.
 */
export const EDITOR_EDITABLE = new InjectionToken<WritableSignal<boolean>>('EDITOR_EDITABLE');
