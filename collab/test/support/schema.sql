-- The collab tables as the backend's Documents context creates them (CONTRACTS C4), for the integration tests; the
-- compose smoke test runs against the real migrations.
CREATE TABLE documents (
    id uuid NOT NULL,
    workspace_id uuid NOT NULL,
    project_id uuid NOT NULL,
    title text NOT NULL,
    brief text NULL,
    created_by_user_id uuid NOT NULL,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    last_edited_at timestamp with time zone NULL,
    last_edited_by_user_id uuid NULL,
    deleted_at timestamp with time zone NULL,
    template_key text NULL,
    purging boolean NOT NULL DEFAULT false,
    CONSTRAINT "PK_documents" PRIMARY KEY (id),
    CONSTRAINT ck_documents_purging CHECK (NOT purging OR deleted_at IS NOT NULL)
);

CREATE TABLE document_projections (
    document_id uuid NOT NULL,
    state_hash text NOT NULL,
    projection jsonb NOT NULL,
    markdown text NOT NULL,
    plain_text text NOT NULL,
    section_ids uuid[] NOT NULL,
    word_count integer NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    search_vector tsvector NOT NULL,
    CONSTRAINT "PK_document_projections" PRIMARY KEY (document_id),
    CONSTRAINT "FK_document_projections_documents_document_id" FOREIGN KEY (document_id) REFERENCES documents (id) ON DELETE CASCADE
);

CREATE TABLE document_states (
    document_id uuid NOT NULL,
    state bytea NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    CONSTRAINT "PK_document_states" PRIMARY KEY (document_id),
    CONSTRAINT "FK_document_states_documents_document_id" FOREIGN KEY (document_id) REFERENCES documents (id) ON DELETE CASCADE
);

CREATE TABLE document_versions (
    id uuid NOT NULL,
    document_id uuid NOT NULL,
    number integer NOT NULL,
    state bytea NOT NULL,
    content jsonb NOT NULL,
    markdown text NOT NULL,
    reason text NOT NULL,
    name text NULL,
    summary text NULL,
    editor_user_ids uuid[] NOT NULL,
    suggestion_id uuid NULL,
    created_at timestamp with time zone NOT NULL,
    CONSTRAINT "PK_document_versions" PRIMARY KEY (id),
    CONSTRAINT "FK_document_versions_documents_document_id" FOREIGN KEY (document_id) REFERENCES documents (id) ON DELETE CASCADE
);

CREATE INDEX "IX_document_projections_search_vector" ON document_projections USING GIN (search_vector);
CREATE UNIQUE INDEX "IX_document_versions_document_id_number" ON document_versions (document_id, number);
CREATE INDEX "IX_documents_project_id" ON documents (project_id);
CREATE INDEX "IX_documents_workspace_id_updated_at" ON documents (workspace_id, updated_at);

-- C4 document_applied_changes: a copy of DocumentsDbContext/20261105085425_AppliedChanges.cs.
CREATE TABLE document_applied_changes (
    document_id uuid NOT NULL,
    change_id uuid NOT NULL,
    kind text NOT NULL,
    mode text NULL,
    applied_at timestamp with time zone NOT NULL,
    CONSTRAINT "PK_document_applied_changes" PRIMARY KEY (document_id, change_id, kind),
    CONSTRAINT "FK_document_applied_changes_documents_document_id" FOREIGN KEY (document_id) REFERENCES documents (id) ON DELETE CASCADE
);

-- C4 document_applied_changes.user_id (a PersonSuggestion's user, C20.3): a copy of
-- DocumentsDbContext/20261106081417_Sharing.cs.
ALTER TABLE document_applied_changes ADD COLUMN user_id uuid NULL;
