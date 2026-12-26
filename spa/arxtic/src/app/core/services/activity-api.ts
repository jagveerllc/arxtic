import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { ActivityCategory, ActivityPage } from '@/api/activity';
import { given, quiet, workspaceApiUrl } from '@/core/services/api-url';

/** The current workspace's activity log (CONTRACTS C50.3), for its Owners and Admins. */
@Injectable({ providedIn: 'root' })
export class ActivityApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  /** Newest first. Quiet: the page says in place when it fails. */
  list(options: { cursor?: string; category?: ActivityCategory | null }): Observable<ActivityPage> {
    return this.http.get<ActivityPage>(
      `${workspaceApiUrl(this.workspaces.current()?.slug)}/activity`,
      { params: given(options), context: quiet() }
    );
  }
}
