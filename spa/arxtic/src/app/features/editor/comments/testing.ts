/** Test data for the comments: threads and comments as the API returns them. Not imported by application code. */
import type { Comment, CommentThread } from './comment-types';

const T1 = '11111111-1111-4111-8111-111111111111';
const ME = '33333333-3333-4333-8333-333333333333';
const BLOCK = '00000000-0000-4000-8000-000000000001';

export function testComment(overrides: Partial<Comment> = {}): Comment {
  return {
    id: 'c1',
    threadId: T1,
    author: { id: ME, name: 'Ada', isGuest: false },
    body: 'Check this.',
    createdAt: '2026-11-06T10:00:00Z',
    editedAt: null,
    deleted: false,
    mentions: [],
    viaAgent: null,
    reactions: [],
    ...overrides,
  };
}

export function testThread(overrides: Partial<CommentThread> = {}): CommentThread {
  const id = overrides.id ?? T1;
  return {
    id,
    documentId: 'd1',
    status: 'Open',
    anchor: { quote: 'priced', blocks: [BLOCK], state: 'Anchored' },
    suggestionId: null,
    createdBy: { id: ME, name: 'Ada', isGuest: false },
    createdAt: '2026-11-06T10:00:00Z',
    resolvedBy: null,
    resolvedAt: null,
    assignee: null,
    assignedBy: null,
    assignedAt: null,
    canResolve: true,
    comments: [testComment({ threadId: id })],
    ...overrides,
  };
}
