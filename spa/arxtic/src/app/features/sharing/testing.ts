/**
 * Test data for sharing (CONTRACTS C16.4). Not imported by application code.
 */
import type {
  DocumentGroupShare,
  DocumentShare,
  PublicPage,
  ShareCandidate,
  ShareGroup,
  ShareLink,
  SharedDocument,
  Sharing,
} from '@/api/sharing';

const ADA = { id: 'u-ada', name: 'Ada Lovelace' };

export function testShare(overrides: Partial<DocumentShare> = {}): DocumentShare {
  return {
    id: 's1',
    user: { id: 'u-bea', name: 'Bea Guest' },
    access: 'View',
    source: 'Direct',
    isMember: false,
    createdAt: '2026-11-05T10:00:00Z',
    createdBy: ADA,
    ...overrides,
  };
}

export function testLink(overrides: Partial<ShareLink> = {}): ShareLink {
  return {
    url: 'https://arxtic.example/l/tok123',
    access: 'View',
    expiresAt: null,
    createdAt: '2026-11-05T10:00:00Z',
    createdBy: ADA,
    redemptions: 2,
    ...overrides,
  };
}

export function testPublicPage(overrides: Partial<PublicPage> = {}): PublicPage {
  return {
    url: 'https://arxtic.example/p/pub456',
    showCitations: false,
    showWaiting: false,
    expiresAt: null,
    createdAt: '2026-11-05T10:00:00Z',
    createdBy: ADA,
    indexable: false,
    ...overrides,
  };
}

export function testSharing(overrides: Partial<Sharing> = {}): Sharing {
  return {
    restricted: false,
    access: 'Edit',
    canManage: true,
    canPublish: true,
    link: null,
    publicPage: null,
    pageHidden: false,
    shares: [],
    groups: [],
    invitations: [],
    guests: { count: 0, limit: null },
    ...overrides,
  };
}

export function testCandidate(overrides: Partial<ShareCandidate> = {}): ShareCandidate {
  return {
    userId: 'u-cy',
    name: 'Cy Outside',
    isMember: false,
    role: null,
    currentAccess: null,
    ...overrides,
  };
}

export function testGroupShare(overrides: Partial<DocumentGroupShare> = {}): DocumentGroupShare {
  return {
    id: 'gs1',
    group: { id: 'g1', name: 'Client team', memberCount: 3 },
    access: 'View',
    createdAt: '2026-11-05T10:00:00Z',
    createdBy: ADA,
    ...overrides,
  };
}

export function testGroup(overrides: Partial<ShareGroup> = {}): ShareGroup {
  return {
    id: 'g1',
    name: 'Client team',
    memberCount: 3,
    documentCount: 1,
    createdAt: '2026-11-05T10:00:00Z',
    createdBy: ADA,
    ...overrides,
  };
}

export function testSharedDocument(overrides: Partial<SharedDocument> = {}): SharedDocument {
  return {
    id: 'd1',
    title: 'Roadmap',
    workspaceName: 'Globex',
    access: 'Comment',
    sharedBy: { id: 'u1', name: 'Ada Lovelace' },
    sharedAt: new Date(Date.now() - 3_600_000).toISOString(),
    lastEditedAt: null,
    ...overrides,
  };
}
