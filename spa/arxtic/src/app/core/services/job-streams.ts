import { Injectable, inject } from '@angular/core';
import { EventStreams } from '@jagveerllc/platform/http';
import type { Observable } from 'rxjs';
import type { JobUpdate } from '@/api/sections';
import { environment } from '../../../environments/environment';

/** Follows jobs (`GET /api/jobs/{jobId}/stream`, C11): how one is now, then each change until it ends. */
@Injectable({ providedIn: 'root' })
export class JobStreams {
  private readonly streams = inject(EventStreams);

  follow(jobId: string): Observable<JobUpdate> {
    return this.streams.follow<JobUpdate>(`${environment.apiUrl}/jobs/${jobId}/stream`);
  }
}
