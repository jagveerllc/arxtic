import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { AiModelChoice } from '@jagveerllc/platform/shell';
import { provideStubAuth, StubAuthProvider } from '@jagveerllc/platform/testing';
import type { AppSettings } from '@/core/config';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { AssistantApiService } from './assistant-api';

const RUN = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';

function setup(settings: Partial<AppSettings> = {}) {
  const auth = new StubAuthProvider().signIn();
  auth.token = 'token-1';
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(settings),
      provideTestWorkspaces(),
      provideStubAuth(auth),
    ],
  });
  return {
    auth,
    api: TestBed.inject(AssistantApiService),
    http: TestBed.inject(HttpTestingController),
  };
}

describe('AssistantApiService', () => {
  it('starts requests on the workspace routes (C28.5)', () => {
    const { api, http } = setup();
    api
      .ask('doc-1', { mode: 'refine', prompt: 'Shorter', selection: { blocks: ['b1'] } })
      .subscribe();
    const ask = http.expectOne('/api/workspaces/acme/documents/doc-1/assistant');
    expect(ask.request.body).toEqual({
      mode: 'refine',
      prompt: 'Shorter',
      selection: { blocks: ['b1'] },
    });
    api.draft({ mode: 'draft', prompt: 'Write', projectId: 'p1' }).subscribe();
    http.expectOne({ method: 'POST', url: '/api/workspaces/acme/assistant' });
    api.cancel(RUN).subscribe();
    http.expectOne({ method: 'POST', url: `/api/workspaces/acme/assistant/runs/${RUN}/cancel` });
    http.verify();
  });

  it('sends the person’s chosen model with every request, and none for the default (C51)', () => {
    const { api, http } = setup({
      ai: {
        models: [
          { id: 'gemini-helium', name: 'Gemini Helium', usageMultiplier: 1, default: true },
          { id: 'gemini-4-neon', name: 'Gemini 4 Neon', usageMultiplier: 2, default: false },
        ],
      },
    });
    TestBed.inject(AiModelChoice).choose('gemini-4-neon');
    api.ask('doc-1', { mode: 'ask', prompt: 'Why?' }).subscribe();
    expect(http.expectOne('/api/workspaces/acme/documents/doc-1/assistant').request.body).toEqual({
      mode: 'ask',
      prompt: 'Why?',
      model: 'gemini-4-neon',
    });
    api.draft({ mode: 'draft', prompt: 'Write', projectId: 'p1' }).subscribe();
    expect(http.expectOne('/api/workspaces/acme/assistant').request.body.model).toBe(
      'gemini-4-neon'
    );
    api.askWorkspace({ question: 'Who?' }).subscribe();
    expect(http.expectOne('/api/workspaces/acme/ask').request.body).toEqual({
      question: 'Who?',
      model: 'gemini-4-neon',
    });
    localStorage.clear();
    http.verify();
  });
});
