import type { DocumentAccess } from '@/api/documents';

/** What a level lets someone do, as people read it. */
export function accessLabel(access: DocumentAccess): string {
  switch (access) {
    case 'Edit':
      return $localize`Can edit`;
    case 'Suggest':
      return $localize`Can suggest`;
    case 'Comment':
      return $localize`Can comment`;
    default:
      return $localize`Can view`;
  }
}
