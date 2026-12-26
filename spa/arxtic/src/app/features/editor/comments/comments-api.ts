import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { EDITOR_DOCUMENT_API } from '../editor-document-api';
import type {
  Comment,
  CommentThread,
  CommentThreadFilter,
  CommentReactionKey,
  CommentThreadPage,
  MentionCandidate,
  StartThreadRequest,
} from './comment-types';
import { given, quiet, quietIf, type QuietOption } from '@/core/services/api-url';

/**
 * The comment routes (C19.5), for members and guests alike: the paths are the same under either prefix, which the
 * editor's document API gives (`routesBase`). Writing a comment (a thread, a reply, an edit) is quiet: the composer
 * keeps the text and says what went wrong beside it, and a moved anchor is retried first. Resolving, reopening and
 * deleting, and reactions, show their errors through the error interceptor; an assignment is quiet too (the panel
 * says what went wrong beside its thread).
 *
 * Provided by the editor page (with the comments store), not the root: the guest shell provides the shared
 * EDITOR_DOCUMENT_API on its route, and a root service would see only the root's.
 */
@Injectable()
export class CommentsApiService {
  private readonly http = inject(HttpClient);
  private readonly documents = inject(EDITOR_DOCUMENT_API);

  private url(path: string): string {
    return `${this.documents.routesBase()}/${path}`;
  }

  private documentUrl(documentId: string, path: string): string {
    return this.url(`documents/${encodeURIComponent(documentId)}/${path}`);
  }

  /** One page of threads, newest activity first, with their comments oldest first. */
  threads(
    documentId: string,
    status: CommentThreadFilter = 'All',
    cursor?: string | null,
    options: QuietOption = {}
  ): Observable<CommentThreadPage> {
    return this.http.get<CommentThreadPage>(this.documentUrl(documentId, 'comments'), {
      params: given({ status, cursor, limit: 100 }),
      context: quietIf(options),
    });
  }

  startThread(documentId: string, request: StartThreadRequest): Observable<CommentThread> {
    return this.http.post<CommentThread>(this.documentUrl(documentId, 'comments'), request, {
      context: quiet(),
    });
  }

  /** A reply to a resolved thread reopens it. */
  reply(threadId: string, body: string): Observable<Comment> {
    return this.http.post<Comment>(
      this.url(`comment-threads/${encodeURIComponent(threadId)}/replies`),
      { body },
      { context: quiet() }
    );
  }

  edit(commentId: string, body: string): Observable<Comment> {
    return this.http.put<Comment>(
      this.url(`comments/${encodeURIComponent(commentId)}`),
      { body },
      { context: quiet() }
    );
  }

  /** Soft-deletes: the comment stays in its thread as "Comment deleted". */
  deleteComment(commentId: string): Observable<void> {
    return this.http.delete<void>(this.url(`comments/${encodeURIComponent(commentId)}`));
  }

  resolve(threadId: string): Observable<CommentThread> {
    return this.http.post<CommentThread>(
      this.url(`comment-threads/${encodeURIComponent(threadId)}/resolve`),
      {}
    );
  }

  reopen(threadId: string): Observable<CommentThread> {
    return this.http.post<CommentThread>(
      this.url(`comment-threads/${encodeURIComponent(threadId)}/reopen`),
      {}
    );
  }

  /** Adds the caller's reaction (adding it twice keeps one); answers the comment with its reactions (C19.8). */
  react(commentId: string, reaction: CommentReactionKey): Observable<Comment> {
    return this.http.put<Comment>(this.reactionUrl(commentId, reaction), {});
  }

  /** Takes the caller's reaction back. */
  unreact(commentId: string, reaction: CommentReactionKey): Observable<Comment> {
    return this.http.delete<Comment>(this.reactionUrl(commentId, reaction));
  }

  /** Assigns the thread to someone who can comment (reopening it if resolved), or to nobody with `null`. */
  assign(threadId: string, userId: string | null): Observable<CommentThread> {
    return this.http.put<CommentThread>(
      this.url(`comment-threads/${encodeURIComponent(threadId)}/assignee`),
      { userId },
      { context: quiet() }
    );
  }

  private reactionUrl(commentId: string, reaction: CommentReactionKey): string {
    return this.url(
      `comments/${encodeURIComponent(commentId)}/reactions/${encodeURIComponent(reaction)}`
    );
  }

  /** Removes the thread; the collab service removes its marks. */
  deleteThread(threadId: string): Observable<void> {
    return this.http.delete<void>(this.url(`comment-threads/${encodeURIComponent(threadId)}`));
  }

  /** People who can be mentioned, by name prefix (at most 20). A failed lookup just finds nobody. */
  mentionCandidates(documentId: string, q: string): Observable<MentionCandidate[]> {
    return this.http.get<MentionCandidate[]>(this.documentUrl(documentId, 'mention-candidates'), {
      params: { q },
      context: quiet(),
    });
  }
}
