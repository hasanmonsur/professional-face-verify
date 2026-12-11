-- FaceVerify schema (idempotent). Applied under an advisory lock by PostgresDatabaseInitializer.

CREATE TABLE IF NOT EXISTS schema_migrations (
    version    integer PRIMARY KEY,
    applied_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS tenants (
    id                    uuid PRIMARY KEY,
    name                  text NOT NULL,
    status                text NOT NULL DEFAULT 'active',
    wrapped_dek           bytea NOT NULL,
    dek_nonce             bytea NOT NULL,
    dek_tag               bytea NOT NULL,
    wrapped_transform_key bytea NOT NULL,
    transform_nonce       bytea NOT NULL,
    transform_tag         bytea NOT NULL,
    transform_version     integer NOT NULL DEFAULT 1,
    kek_version           integer NOT NULL,
    created_at            timestamptz NOT NULL,
    updated_at            timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS tenants_status_idx ON tenants (status);

CREATE TABLE IF NOT EXISTS api_keys (
    id           uuid PRIMARY KEY,
    tenant_id    uuid NOT NULL REFERENCES tenants (id) ON DELETE CASCADE,
    name         text NOT NULL,
    key_prefix   text NOT NULL,
    key_hash     bytea NOT NULL,
    scopes       text[] NOT NULL DEFAULT '{}',
    created_at   timestamptz NOT NULL,
    expires_at   timestamptz NULL,
    revoked_at   timestamptz NULL,
    last_used_at timestamptz NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS api_keys_prefix_uidx ON api_keys (key_prefix);
CREATE INDEX IF NOT EXISTS api_keys_tenant_idx ON api_keys (tenant_id);

CREATE TABLE IF NOT EXISTS subjects (
    id                uuid PRIMARY KEY,
    tenant_id         uuid NOT NULL REFERENCES tenants (id) ON DELETE CASCADE,
    external_id       text NOT NULL,
    display_name      text NULL,
    embedding_dim     integer NOT NULL,
    engine_id         text NOT NULL,
    transform_version integer NOT NULL,
    template_version  integer NOT NULL DEFAULT 1,
    ciphertext        bytea NOT NULL,
    nonce             bytea NOT NULL,
    tag               bytea NOT NULL,
    quality           real NOT NULL,
    images_count      integer NOT NULL,
    consent_at        timestamptz NOT NULL,
    consent_version   text NOT NULL,
    created_at        timestamptz NOT NULL,
    updated_at        timestamptz NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS subjects_tenant_external_uidx ON subjects (tenant_id, external_id);
CREATE INDEX IF NOT EXISTS subjects_tenant_updated_idx ON subjects (tenant_id, updated_at DESC);

CREATE SEQUENCE IF NOT EXISTS audit_events_id_seq;

CREATE TABLE IF NOT EXISTS audit_events (
    id               bigint NOT NULL DEFAULT nextval('audit_events_id_seq'),
    occurred_at      timestamptz NOT NULL,
    tenant_id        uuid NULL,
    event_type       text NOT NULL,
    outcome          text NOT NULL,
    subject_id       uuid NULL,
    external_id_hash bytea NULL,
    request_id       text NULL,
    client_ip_hash   bytea NULL,
    user_agent_hash  bytea NULL,
    metadata         jsonb NOT NULL DEFAULT '{}'::jsonb,
    integrity        bytea NOT NULL,
    PRIMARY KEY (id, occurred_at)
) PARTITION BY RANGE (occurred_at);

CREATE TABLE IF NOT EXISTS audit_events_default PARTITION OF audit_events DEFAULT;

CREATE INDEX IF NOT EXISTS audit_events_tenant_time_idx ON audit_events (tenant_id, occurred_at DESC);
CREATE INDEX IF NOT EXISTS audit_events_type_time_idx ON audit_events (event_type, occurred_at DESC);

INSERT INTO schema_migrations (version) VALUES (1) ON CONFLICT (version) DO NOTHING;
