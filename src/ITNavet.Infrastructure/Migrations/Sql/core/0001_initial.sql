-- IT-NAVET Core, migration 0001: installation, lokala konton, sessioner, behörighetsgrund och audit.
-- Konventioner: core_-prefix, InnoDB, utf8mb4, UTC-tider i DATETIME(6), GUID som CHAR(36) ascii.
-- Migrationer är oföränderliga när de väl körts; checksumman kontrolleras vid varje körning.

CREATE TABLE core_installation (
    id TINYINT UNSIGNED NOT NULL,
    installation_id CHAR(36) CHARACTER SET ascii NOT NULL,
    created_at DATETIME(6) NOT NULL,
    bootstrap_completed_at DATETIME(6) NULL,
    bootstrap_user_id CHAR(36) CHARACTER SET ascii NULL,
    PRIMARY KEY (id),
    CONSTRAINT ck_core_installation_singleton CHECK (id = 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

INSERT INTO core_installation (id, installation_id, created_at) VALUES (1, UUID(), UTC_TIMESTAMP(6));

-- Ett användarkonto är en autentiserbar identitet. Koppling till person (verksamhetsreferens)
-- tillkommer i leverans B. password_hash är NULL för konton utan lokal inloggning.
CREATE TABLE core_user (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    user_name VARCHAR(100) NOT NULL,
    normalized_user_name VARCHAR(100) NOT NULL,
    display_name VARCHAR(200) NOT NULL,
    password_hash VARCHAR(500) NULL,
    security_stamp VARCHAR(100) NOT NULL,
    concurrency_stamp VARCHAR(100) NOT NULL,
    -- TOTP-hemligheten är skyddad med ASP.NET Data Protection; nycklarna finns utanför databasen och Git.
    authenticator_key_protected VARCHAR(1000) NULL,
    two_factor_enabled TINYINT(1) NOT NULL DEFAULT 0,
    lockout_enabled TINYINT(1) NOT NULL DEFAULT 1,
    lockout_end DATETIME(6) NULL,
    access_failed_count INT NOT NULL DEFAULT 0,
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    deactivated_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_user_normalized_user_name (normalized_user_name)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Återställningskoder lagras envägshashade och kan användas en gång.
CREATE TABLE core_user_recovery_code (
    id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    code_hash VARCHAR(500) NOT NULL,
    created_at DATETIME(6) NOT NULL,
    used_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    KEY ix_core_user_recovery_code_user (user_id, used_at),
    CONSTRAINT fk_core_user_recovery_code_user FOREIGN KEY (user_id) REFERENCES core_user (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Skydd mot återanvändning av en TOTP-kod inom dess giltighetsfönster.
CREATE TABLE core_user_totp_use (
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    code_hash CHAR(64) CHARACTER SET ascii NOT NULL,
    used_at DATETIME(6) NOT NULL,
    PRIMARY KEY (user_id, code_hash),
    KEY ix_core_user_totp_use_used_at (used_at),
    CONSTRAINT fk_core_user_totp_use_user FOREIGN KEY (user_id) REFERENCES core_user (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Serverlagrade sessioner. Cookien bär endast ett slumpat sessions-ID i krypterad form.
CREATE TABLE core_user_session (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    created_at DATETIME(6) NOT NULL,
    last_seen_at DATETIME(6) NOT NULL,
    absolute_expires_at DATETIME(6) NOT NULL,
    revoked_at DATETIME(6) NULL,
    revoked_reason VARCHAR(50) NULL,
    auth_methods VARCHAR(50) NOT NULL,
    ip_address VARCHAR(45) NULL,
    user_agent VARCHAR(300) NULL,
    PRIMARY KEY (id),
    KEY ix_core_user_session_user (user_id, revoked_at),
    CONSTRAINT fk_core_user_session_user FOREIGN KEY (user_id) REFERENCES core_user (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Behörighetsgrund. Leverans A utvärderar Global-scope; organisations- och resursscope,
-- delegation och gruppmappning byggs ut i leverans B ovanpå samma tabeller.
CREATE TABLE core_permission (
    permission_key VARCHAR(150) CHARACTER SET ascii NOT NULL,
    owner_component VARCHAR(150) CHARACTER SET ascii NOT NULL,
    description VARCHAR(500) NOT NULL,
    is_protected TINYINT(1) NOT NULL DEFAULT 0,
    created_at DATETIME(6) NOT NULL,
    PRIMARY KEY (permission_key)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_role (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    role_key VARCHAR(100) CHARACTER SET ascii NOT NULL,
    name VARCHAR(200) NOT NULL,
    description VARCHAR(1000) NOT NULL,
    is_system TINYINT(1) NOT NULL DEFAULT 0,
    is_protected TINYINT(1) NOT NULL DEFAULT 0,
    is_danger TINYINT(1) NOT NULL DEFAULT 0,
    created_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_role_key (role_key)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_permission_grant (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    permission_key VARCHAR(150) CHARACTER SET ascii NOT NULL,
    role_id CHAR(36) CHARACTER SET ascii NULL,
    user_id CHAR(36) CHARACTER SET ascii NULL,
    effect ENUM('allow', 'deny') NOT NULL,
    scope_type ENUM('global', 'organisation', 'organisation_unit', 'module', 'resource') NOT NULL,
    scope_id CHAR(36) CHARACTER SET ascii NULL,
    include_descendants TINYINT(1) NOT NULL DEFAULT 0,
    created_at DATETIME(6) NOT NULL,
    created_by CHAR(36) CHARACTER SET ascii NULL,
    PRIMARY KEY (id),
    KEY ix_core_permission_grant_role (role_id, permission_key),
    KEY ix_core_permission_grant_user (user_id, permission_key),
    CONSTRAINT fk_core_permission_grant_permission FOREIGN KEY (permission_key) REFERENCES core_permission (permission_key),
    CONSTRAINT fk_core_permission_grant_role FOREIGN KEY (role_id) REFERENCES core_role (id),
    CONSTRAINT fk_core_permission_grant_user FOREIGN KEY (user_id) REFERENCES core_user (id),
    CONSTRAINT ck_core_permission_grant_principal CHECK ((role_id IS NULL) <> (user_id IS NULL)),
    CONSTRAINT ck_core_permission_grant_scope CHECK ((scope_type = 'global') = (scope_id IS NULL))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_role_assignment (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    role_id CHAR(36) CHARACTER SET ascii NOT NULL,
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    scope_type ENUM('global', 'organisation', 'organisation_unit', 'module', 'resource') NOT NULL,
    scope_id CHAR(36) CHARACTER SET ascii NULL,
    include_descendants TINYINT(1) NOT NULL DEFAULT 0,
    created_at DATETIME(6) NOT NULL,
    created_by CHAR(36) CHARACTER SET ascii NULL,
    expires_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    KEY ix_core_role_assignment_user (user_id),
    CONSTRAINT fk_core_role_assignment_role FOREIGN KEY (role_id) REFERENCES core_role (id),
    CONSTRAINT fk_core_role_assignment_user FOREIGN KEY (user_id) REFERENCES core_user (id),
    CONSTRAINT ck_core_role_assignment_scope CHECK ((scope_type = 'global') = (scope_id IS NULL))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Säkerhetsaudit. Runtimekontot får endast SELECT och INSERT på tabellen (se RuntimeGrants).
-- Det skyddar mot appens egna kodvägar, inte mot en databas- eller serveradministratör.
CREATE TABLE core_audit_event (
    id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
    event_id CHAR(36) CHARACTER SET ascii NOT NULL,
    occurred_at DATETIME(6) NOT NULL,
    actor_kind ENUM('user', 'service', 'system', 'anonymous', 'server_cli') NOT NULL,
    actor_user_id CHAR(36) CHARACTER SET ascii NULL,
    technical_identity VARCHAR(200) NULL,
    organisation_id CHAR(36) CHARACTER SET ascii NULL,
    operation VARCHAR(100) CHARACTER SET ascii NOT NULL,
    resource_type VARCHAR(100) NULL,
    resource_id VARCHAR(100) NULL,
    outcome ENUM('success', 'failure', 'denied') NOT NULL,
    correlation_id VARCHAR(100) NULL,
    ip_address VARCHAR(45) NULL,
    details JSON NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_audit_event_event_id (event_id),
    KEY ix_core_audit_event_occurred (occurred_at),
    KEY ix_core_audit_event_actor (actor_user_id, occurred_at),
    KEY ix_core_audit_event_operation (operation, occurred_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

INSERT INTO core_permission (permission_key, owner_component, description, is_protected, created_at) VALUES
    ('core.admin.access', 'core', 'Öppna administrationen (/admin). Inloggning i sig ger ingen administrationsrätt.', 1, UTC_TIMESTAMP(6)),
    ('core.audit.read', 'core', 'Läsa säkerhetsaudit.', 1, UTC_TIMESTAMP(6)),
    ('core.system.status.read', 'core', 'Läsa detaljerad driftstatus.', 1, UTC_TIMESTAMP(6));

INSERT INTO core_role (id, role_key, name, description, is_system, is_protected, is_danger, created_at) VALUES
    (UUID(), 'core.sysadmin', 'Sysadmin',
     'DANGER: Full teknisk administration av Core, förtroendenycklar, tillägg och återställningsåtgärder. Rollen kan ändra systemets säkerhet. Ger inte automatisk läsrätt till verksamhetsdata.',
     1, 1, 1, UTC_TIMESTAMP(6));

INSERT INTO core_permission_grant (id, permission_key, role_id, user_id, effect, scope_type, scope_id, created_at)
SELECT UUID(), p.permission_key, r.id, NULL, 'allow', 'global', NULL, UTC_TIMESTAMP(6)
FROM core_permission p CROSS JOIN core_role r
WHERE r.role_key = 'core.sysadmin'
  AND p.permission_key IN ('core.admin.access', 'core.audit.read', 'core.system.status.read');
