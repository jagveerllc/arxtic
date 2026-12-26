import type { Routes } from '@angular/router';
import type { EditorPageComponent } from '@/features/editor/editor.page';
import { EDITOR_DOCUMENT_API } from '@/features/editor/editor-document-api';
import { SharedEditorDocumentApi } from './shared-editor-document-api';

/**
 * `/shared/d/:docId`, the guest shell (CONTRACTS C16.3): the editor page on the shared routes, with no workspace
 * around it (no History, no workspace links, no sources or section settings). Loaded lazily with the editor.
 */
export const SHARED_DOCUMENT_ROUTES: Routes = [
  {
    path: '',
    canDeactivate: [(page: EditorPageComponent | null) => page?.canLeave() ?? true],
    providers: [{ provide: EDITOR_DOCUMENT_API, useClass: SharedEditorDocumentApi }],
    loadComponent: () => import('@/features/editor/editor.page').then((m) => m.EditorPageComponent),
  },
];
