-- IT-NAVET Core, migration 0003 (leverans C): resursregister, ärenden, numrering, historik,
-- kommentarer, bilagor, notifieringar, jobbkö, schemaläggning, outbox och dashboard.

-- Resursregistret håller organisation och objektreferens för generella funktioner (kommentarer,
-- bilagor). Resurstypen bestämmer vilka permissions som gäller; klienten kan aldrig ange typen.
CREATE TABLE core_resource_type (
    type_key VARCHAR(100) CHARACTER SET ascii NOT NULL,
    owner_component VARCHAR(150) CHARACTER SET ascii NOT NULL,
    read_permission VARCHAR(150) CHARACTER SET ascii NOT NULL,
    write_permission VARCHAR(150) CHARACTER SET ascii NOT NULL,
    PRIMARY KEY (type_key),
    CONSTRAINT fk_core_resource_type_read FOREIGN KEY (read_permission) REFERENCES core_permission (permission_key),
    CONSTRAINT fk_core_resource_type_write FOREIGN KEY (write_permission) REFERENCES core_permission (permission_key)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_resource (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    resource_type VARCHAR(100) CHARACTER SET ascii NOT NULL,
    organisation_id CHAR(36) CHARACTER SET ascii NOT NULL,
    organisation_unit_id CHAR(36) CHARACTER SET ascii NULL,
    module_id VARCHAR(150) CHARACTER SET ascii NULL,
    created_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    KEY ix_core_resource_org (organisation_id, organisation_unit_id),
    CONSTRAINT fk_core_resource_type FOREIGN KEY (resource_type) REFERENCES core_resource_type (type_key),
    CONSTRAINT fk_core_resource_org FOREIGN KEY (organisation_id) REFERENCES core_organisation (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Ärendenummerprefix registreras i katalogen och ägs av en komponent.
CREATE TABLE core_case_prefix (
    prefix VARCHAR(10) CHARACTER SET ascii NOT NULL,
    owner_component VARCHAR(150) CHARACTER SET ascii NOT NULL,
    description VARCHAR(300) NOT NULL,
    PRIMARY KEY (prefix),
    CONSTRAINT ck_core_case_prefix CHECK (REGEXP_LIKE(prefix, '^[A-Z]{2,6}$', 'c'))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Ärendetyp: modulkontraktet definierar statusar, tillåtna övergångar och krav för avslut.
-- Inga SQL-uttryck eller exekverbar policy lagras här, bara data.
CREATE TABLE core_case_type (
    type_key VARCHAR(100) CHARACTER SET ascii NOT NULL,
    owner_component VARCHAR(150) CHARACTER SET ascii NOT NULL,
    module_id VARCHAR(150) CHARACTER SET ascii NULL,
    prefix VARCHAR(10) CHARACTER SET ascii NOT NULL,
    name VARCHAR(200) NOT NULL,
    read_permission VARCHAR(150) CHARACTER SET ascii NOT NULL,
    create_permission VARCHAR(150) CHARACTER SET ascii NOT NULL,
    update_permission VARCHAR(150) CHARACTER SET ascii NOT NULL,
    initial_status VARCHAR(50) CHARACTER SET ascii NOT NULL,
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    PRIMARY KEY (type_key),
    CONSTRAINT fk_core_case_type_prefix FOREIGN KEY (prefix) REFERENCES core_case_prefix (prefix),
    CONSTRAINT fk_core_case_type_read FOREIGN KEY (read_permission) REFERENCES core_permission (permission_key),
    CONSTRAINT fk_core_case_type_create FOREIGN KEY (create_permission) REFERENCES core_permission (permission_key),
    CONSTRAINT fk_core_case_type_update FOREIGN KEY (update_permission) REFERENCES core_permission (permission_key)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_case_status (
    type_key VARCHAR(100) CHARACTER SET ascii NOT NULL,
    status_key VARCHAR(50) CHARACTER SET ascii NOT NULL,
    label VARCHAR(100) NOT NULL,
    is_closed TINYINT(1) NOT NULL DEFAULT 0,
    sort_order INT NOT NULL DEFAULT 0,
    PRIMARY KEY (type_key, status_key),
    CONSTRAINT fk_core_case_status_type FOREIGN KEY (type_key) REFERENCES core_case_type (type_key)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_case_transition (
    type_key VARCHAR(100) CHARACTER SET ascii NOT NULL,
    from_status VARCHAR(50) CHARACTER SET ascii NOT NULL,
    to_status VARCHAR(50) CHARACTER SET ascii NOT NULL,
    requires_resolution TINYINT(1) NOT NULL DEFAULT 0,
    PRIMARY KEY (type_key, from_status, to_status),
    CONSTRAINT fk_core_case_transition_from FOREIGN KEY (type_key, from_status) REFERENCES core_case_status (type_key, status_key),
    CONSTRAINT fk_core_case_transition_to FOREIGN KEY (type_key, to_status) REFERENCES core_case_status (type_key, status_key)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Gemensam räknare per månad (ÅÅMM i verksamhetens tidszon) över alla prefix, bolag och moduler.
CREATE TABLE core_case_sequence (
    period CHAR(4) CHARACTER SET ascii NOT NULL,
    last_number INT NOT NULL,
    PRIMARY KEY (period),
    CONSTRAINT ck_core_case_sequence_max CHECK (last_number BETWEEN 1 AND 99999)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_case (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    organisation_id CHAR(36) CHARACTER SET ascii NOT NULL,
    organisation_unit_id CHAR(36) CHARACTER SET ascii NULL,
    module_id VARCHAR(150) CHARACTER SET ascii NULL,
    type_key VARCHAR(100) CHARACTER SET ascii NOT NULL,
    case_number VARCHAR(20) CHARACTER SET ascii NOT NULL,
    period CHAR(4) CHARACTER SET ascii NOT NULL,
    sequence_number INT NOT NULL,
    title VARCHAR(300) NOT NULL,
    description TEXT NULL,
    status_key VARCHAR(50) CHARACTER SET ascii NOT NULL,
    resolution TEXT NULL,
    assignee_user_id CHAR(36) CHARACTER SET ascii NULL,
    assignee_unit_id CHAR(36) CHARACTER SET ascii NULL,
    person_id CHAR(36) CHARACTER SET ascii NULL,
    place_id CHAR(36) CHARACTER SET ascii NULL,
    created_at DATETIME(6) NOT NULL,
    created_by VARCHAR(80) CHARACTER SET ascii NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    updated_by VARCHAR(80) CHARACTER SET ascii NOT NULL,
    closed_at DATETIME(6) NULL,
    version INT NOT NULL DEFAULT 1,
    idempotency_key VARCHAR(100) NULL,
    request_hash CHAR(64) CHARACTER SET ascii NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_case_number (case_number),
    UNIQUE KEY ux_core_case_period_sequence (period, sequence_number),
    UNIQUE KEY ux_core_case_idempotency (created_by, idempotency_key),
    KEY ix_core_case_org_status (organisation_id, status_key, updated_at),
    KEY ix_core_case_unit (organisation_unit_id),
    KEY ix_core_case_module (module_id),
    KEY ix_core_case_assignee (assignee_user_id, status_key),
    KEY ix_core_case_person (person_id),
    CONSTRAINT fk_core_case_resource FOREIGN KEY (id) REFERENCES core_resource (id),
    CONSTRAINT fk_core_case_org FOREIGN KEY (organisation_id) REFERENCES core_organisation (id),
    CONSTRAINT fk_core_case_type FOREIGN KEY (type_key) REFERENCES core_case_type (type_key),
    CONSTRAINT fk_core_case_status FOREIGN KEY (type_key, status_key) REFERENCES core_case_status (type_key, status_key),
    CONSTRAINT fk_core_case_person FOREIGN KEY (person_id) REFERENCES core_person (id),
    CONSTRAINT fk_core_case_place FOREIGN KEY (place_id) REFERENCES core_place (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Verksamhetshistorik (inte säkerhetsaudit). Läses av den som får läsa ärendet.
CREATE TABLE core_case_history (
    id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
    case_id CHAR(36) CHARACTER SET ascii NOT NULL,
    occurred_at DATETIME(6) NOT NULL,
    actor VARCHAR(80) CHARACTER SET ascii NOT NULL,
    action VARCHAR(50) CHARACTER SET ascii NOT NULL,
    field VARCHAR(50) CHARACTER SET ascii NULL,
    old_value VARCHAR(1000) NULL,
    new_value VARCHAR(1000) NULL,
    PRIMARY KEY (id),
    KEY ix_core_case_history_case (case_id, occurred_at),
    CONSTRAINT fk_core_case_history_case FOREIGN KEY (case_id) REFERENCES core_case (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_comment (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    resource_id CHAR(36) CHARACTER SET ascii NOT NULL,
    author VARCHAR(80) CHARACTER SET ascii NOT NULL,
    body TEXT NOT NULL,
    format ENUM('text', 'markdown') NOT NULL,
    is_internal TINYINT(1) NOT NULL DEFAULT 0,
    created_at DATETIME(6) NOT NULL,
    edited_at DATETIME(6) NULL,
    version INT NOT NULL DEFAULT 1,
    PRIMARY KEY (id),
    KEY ix_core_comment_resource (resource_id, created_at),
    CONSTRAINT fk_core_comment_resource FOREIGN KEY (resource_id) REFERENCES core_resource (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_comment_revision (
    id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
    comment_id CHAR(36) CHARACTER SET ascii NOT NULL,
    body TEXT NOT NULL,
    replaced_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    KEY ix_core_comment_revision (comment_id),
    CONSTRAINT fk_core_comment_revision FOREIGN KEY (comment_id) REFERENCES core_comment (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Bilagor: filen ligger utanför webbroten under en slumpad nyckel. Ursprungligt namn är metadata.
CREATE TABLE core_attachment (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    resource_id CHAR(36) CHARACTER SET ascii NOT NULL,
    storage_key CHAR(64) CHARACTER SET ascii NOT NULL,
    original_name VARCHAR(255) NOT NULL,
    content_type VARCHAR(100) CHARACTER SET ascii NOT NULL,
    size_bytes BIGINT NOT NULL,
    sha256 CHAR(64) CHARACTER SET ascii NOT NULL,
    status ENUM('pending_scan', 'available', 'infected', 'rejected') NOT NULL,
    scan_result VARCHAR(300) NULL,
    uploaded_by VARCHAR(80) CHARACTER SET ascii NOT NULL,
    created_at DATETIME(6) NOT NULL,
    scanned_at DATETIME(6) NULL,
    deleted_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_attachment_storage (storage_key),
    KEY ix_core_attachment_resource (resource_id, deleted_at),
    KEY ix_core_attachment_status (status),
    CONSTRAINT fk_core_attachment_resource FOREIGN KEY (resource_id) REFERENCES core_resource (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_notification (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    resource_id CHAR(36) CHARACTER SET ascii NULL,
    kind VARCHAR(100) CHARACTER SET ascii NOT NULL,
    title VARCHAR(300) NOT NULL,
    created_at DATETIME(6) NOT NULL,
    read_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    KEY ix_core_notification_user (user_id, read_at, created_at),
    CONSTRAINT fk_core_notification_user FOREIGN KEY (user_id) REFERENCES core_user (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Jobbkö: claim med lease, retry med backoff, idempotensnyckel.
CREATE TABLE core_job (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    kind VARCHAR(150) CHARACTER SET ascii NOT NULL,
    owner_component VARCHAR(150) CHARACTER SET ascii NOT NULL,
    payload JSON NULL,
    principal_kind ENUM('user', 'service', 'system') NOT NULL DEFAULT 'system',
    principal_id CHAR(36) CHARACTER SET ascii NULL,
    status ENUM('pending', 'running', 'succeeded', 'dead') NOT NULL,
    attempts INT NOT NULL DEFAULT 0,
    max_attempts INT NOT NULL DEFAULT 5,
    run_after DATETIME(6) NOT NULL,
    locked_by VARCHAR(100) NULL,
    locked_until DATETIME(6) NULL,
    last_error VARCHAR(1000) NULL,
    idempotency_key VARCHAR(200) NULL,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    completed_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_job_idempotency (idempotency_key),
    KEY ix_core_job_claim (status, run_after),
    KEY ix_core_job_lease (status, locked_until)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Schemalagt arbete i databasen: överlever omstart, skyddat mot dubbel körning genom CAS på next_run_at.
CREATE TABLE core_schedule (
    schedule_key VARCHAR(150) CHARACTER SET ascii NOT NULL,
    job_kind VARCHAR(150) CHARACTER SET ascii NOT NULL,
    owner_component VARCHAR(150) CHARACTER SET ascii NOT NULL,
    interval_seconds INT NOT NULL,
    next_run_at DATETIME(6) NOT NULL,
    last_enqueued_at DATETIME(6) NULL,
    is_enabled TINYINT(1) NOT NULL DEFAULT 1,
    PRIMARY KEY (schedule_key),
    CONSTRAINT ck_core_schedule_interval CHECK (interval_seconds >= 10)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Outbox: händelser skrivs i samma transaktion som verksamhetsändringen.
CREATE TABLE core_outbox (
    id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
    event_id CHAR(36) CHARACTER SET ascii NOT NULL,
    event_type VARCHAR(150) CHARACTER SET ascii NOT NULL,
    resource_id CHAR(36) CHARACTER SET ascii NULL,
    payload JSON NOT NULL,
    created_at DATETIME(6) NOT NULL,
    dispatched_at DATETIME(6) NULL,
    attempts INT NOT NULL DEFAULT 0,
    last_error VARCHAR(1000) NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_outbox_event (event_id),
    KEY ix_core_outbox_pending (dispatched_at, id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_dashboard (
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    schema_version INT NOT NULL,
    layout JSON NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    version INT NOT NULL DEFAULT 1,
    PRIMARY KEY (user_id),
    CONSTRAINT fk_core_dashboard_user FOREIGN KEY (user_id) REFERENCES core_user (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

INSERT INTO core_permission (permission_key, owner_component, description, is_protected, created_at) VALUES
    ('core.cases.read', 'core', 'Läsa gemensamma ärenden, kommentarer, bilagor och historik.', 0, UTC_TIMESTAMP(6)),
    ('core.cases.create', 'core', 'Skapa gemensamma ärenden.', 0, UTC_TIMESTAMP(6)),
    ('core.cases.update', 'core', 'Ändra, tilldela och byta status på gemensamma ärenden, kommentera och ladda upp bilagor.', 0, UTC_TIMESTAMP(6)),
    ('core.cases.export', 'core', 'Exportera ärendelistor.', 0, UTC_TIMESTAMP(6)),
    ('core.comments.internal', 'core', 'Läsa och skriva interna kommentarer.', 0, UTC_TIMESTAMP(6)),
    ('core.privacy.export', 'core', 'Ta fram uppgifter om en person (registerutdrag).', 1, UTC_TIMESTAMP(6)),
    ('core.jobs.read', 'core', 'Läsa jobbkö och schemalagt arbete.', 1, UTC_TIMESTAMP(6));

INSERT INTO core_permission_grant (id, permission_key, role_id, effect, scope_type, scope_id, created_at)
SELECT UUID(), p.permission_key, r.id, 'allow', 'global', NULL, UTC_TIMESTAMP(6)
FROM core_permission p CROSS JOIN core_role r
WHERE r.role_key = 'core.sysadmin' AND p.permission_key IN ('core.jobs.read');

INSERT INTO core_resource_type (type_key, owner_component, read_permission, write_permission) VALUES
    ('core.case', 'core', 'core.cases.read', 'core.cases.update');

INSERT INTO core_case_prefix (prefix, owner_component, description) VALUES ('IN', 'core', 'Gemensamma ärenden i Core');

INSERT INTO core_case_type (type_key, owner_component, module_id, prefix, name, read_permission, create_permission, update_permission, initial_status)
VALUES ('core.case', 'core', NULL, 'IN', 'Gemensamt ärende', 'core.cases.read', 'core.cases.create', 'core.cases.update', 'new');

INSERT INTO core_case_status (type_key, status_key, label, is_closed, sort_order) VALUES
    ('core.case', 'new', 'Ny', 0, 1),
    ('core.case', 'in_progress', 'Pågår', 0, 2),
    ('core.case', 'waiting', 'Väntar', 0, 3),
    ('core.case', 'closed', 'Avslutad', 1, 4);

INSERT INTO core_case_transition (type_key, from_status, to_status, requires_resolution) VALUES
    ('core.case', 'new', 'in_progress', 0),
    ('core.case', 'new', 'closed', 1),
    ('core.case', 'in_progress', 'waiting', 0),
    ('core.case', 'waiting', 'in_progress', 0),
    ('core.case', 'in_progress', 'closed', 1),
    ('core.case', 'closed', 'in_progress', 0);

INSERT INTO core_schedule (schedule_key, job_kind, owner_component, interval_seconds, next_run_at) VALUES
    ('core.attachments.rescan', 'core.attachments.scan_pending', 'core', 300, UTC_TIMESTAMP(6));
