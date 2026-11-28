CREATE TABLE IF NOT EXISTS configuration_revision (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    revision bigint NOT NULL DEFAULT 0
);
INSERT INTO configuration_revision(singleton) VALUES (true) ON CONFLICT DO NOTHING;

CREATE TABLE IF NOT EXISTS recipients (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text NOT NULL,
    email text NOT NULL UNIQUE CHECK (email = lower(email)),
    is_active boolean NOT NULL DEFAULT true
);

CREATE TABLE IF NOT EXISTS keyword_groups (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text NOT NULL UNIQUE,
    min_score numeric NOT NULL CHECK (min_score > 0),
    weights jsonb NOT NULL,
    is_active boolean NOT NULL DEFAULT true
);

CREATE TABLE IF NOT EXISTS group_recipients (
    group_id bigint NOT NULL REFERENCES keyword_groups ON DELETE CASCADE,
    recipient_id bigint NOT NULL REFERENCES recipients ON DELETE CASCADE,
    PRIMARY KEY (group_id, recipient_id)
);

CREATE TABLE IF NOT EXISTS keywords (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    group_id bigint NOT NULL REFERENCES keyword_groups ON DELETE CASCADE,
    keyword_text text NOT NULL,
    match_mode text NOT NULL CHECK (match_mode IN ('EXACT_PHRASE', 'ALL_TOKENS', 'ANY_TOKEN')),
    required_keywords text[] NOT NULL,
    exclude_keywords text[] NOT NULL,
    search_scopes text[] NOT NULL,
    weight_score numeric NOT NULL CHECK (weight_score > 0),
    is_active boolean NOT NULL DEFAULT true
);

CREATE TABLE IF NOT EXISTS packages (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    external_id text NOT NULL UNIQUE,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS package_versions (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    package_id bigint NOT NULL REFERENCES packages,
    version_key text NOT NULL,
    content jsonb NOT NULL,
    raw_payload jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    processed_at timestamptz,
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    attempt_count integer NOT NULL DEFAULT 0,
    last_error text,
    UNIQUE (package_id, version_key)
);
CREATE INDEX IF NOT EXISTS package_versions_pending ON package_versions(next_attempt_at, id)
    WHERE processed_at IS NULL;

CREATE TABLE IF NOT EXISTS document_pages (
    version_id bigint NOT NULL REFERENCES package_versions ON DELETE CASCADE,
    attachment_key text NOT NULL,
    attachment_name text NOT NULL,
    page_number integer NOT NULL,
    method text NOT NULL CHECK (method IN ('TEXT', 'OCR')),
    content text NOT NULL,
    PRIMARY KEY (version_id, attachment_key, page_number)
);

CREATE TABLE IF NOT EXISTS matches (
    version_id bigint NOT NULL REFERENCES package_versions ON DELETE CASCADE,
    group_id bigint NOT NULL,
    group_name text NOT NULL,
    score numeric NOT NULL,
    evidence jsonb NOT NULL,
    PRIMARY KEY (version_id, group_id)
);

CREATE TABLE IF NOT EXISTS poll_runs (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    started_at timestamptz NOT NULL DEFAULT now(),
    finished_at timestamptz,
    fetched_count integer NOT NULL DEFAULT 0,
    new_count integer NOT NULL DEFAULT 0,
    matched_count integer NOT NULL DEFAULT 0,
    status text NOT NULL CHECK (status IN ('RUNNING', 'SUCCESS', 'PARTIAL', 'FAILED', 'INTERRUPTED')),
    error_message text
);
CREATE INDEX IF NOT EXISTS poll_runs_latest ON poll_runs(started_at DESC, id DESC);

CREATE TABLE IF NOT EXISTS source_errors (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    run_id bigint NOT NULL REFERENCES poll_runs ON DELETE CASCADE,
    raw_payload text NOT NULL,
    error_message text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS notifications (
    package_id bigint NOT NULL REFERENCES packages,
    recipient_email text NOT NULL CHECK (recipient_email = lower(recipient_email)),
    version_id bigint NOT NULL REFERENCES package_versions,
    run_id bigint NOT NULL REFERENCES poll_runs,
    payload jsonb NOT NULL,
    status text NOT NULL DEFAULT 'PENDING'
        CHECK (status IN ('PENDING', 'SENDING', 'SENT', 'UNCERTAIN', 'CANCELLED')),
    digest_id uuid,
    updated_at timestamptz NOT NULL DEFAULT now(),
    error_message text,
    PRIMARY KEY (package_id, recipient_email)
);
CREATE INDEX IF NOT EXISTS notifications_pending ON notifications(recipient_email, run_id)
    WHERE status = 'PENDING';

CREATE TABLE IF NOT EXISTS smtp_settings (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    protected_settings text NOT NULL
);

CREATE TABLE IF NOT EXISTS tender_department_account (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    password_hash text,
    session_version uuid NOT NULL
);

INSERT INTO tender_department_account(singleton, session_version)
VALUES (true, '00000000-0000-0000-0000-000000000000')
ON CONFLICT DO NOTHING;

