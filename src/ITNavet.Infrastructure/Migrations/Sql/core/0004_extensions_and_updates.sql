-- IT-NAVET Core, migration 0004 (leverans D–E): tilläggskatalog, paket, installationsplaner,
-- godkännanden, installationskörningar och underhållsläge.

CREATE TABLE core_extension (
    id VARCHAR(150) CHARACTER SET ascii NOT NULL,
    kind ENUM('module', 'plugin') NOT NULL,
    name VARCHAR(100) NOT NULL,
    publisher VARCHAR(100) NOT NULL,
    table_prefix VARCHAR(20) CHARACTER SET ascii NOT NULL,
    installed_version VARCHAR(60) CHARACTER SET ascii NULL,
    is_enabled TINYINT(1) NOT NULL DEFAULT 0,
    state ENUM('installed', 'disabled', 'uninstalled') NOT NULL,
    installed_at DATETIME(6) NULL,
    updated_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_extension_prefix (table_prefix)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Installerad version med manifest och checksummor; används för att verifiera filerna innan laddning.
CREATE TABLE core_extension_version (
    extension_id VARCHAR(150) CHARACTER SET ascii NOT NULL,
    version VARCHAR(60) CHARACTER SET ascii NOT NULL,
    package_id CHAR(36) CHARACTER SET ascii NULL,
    manifest JSON NOT NULL,
    checksums JSON NOT NULL,
    install_path VARCHAR(500) NOT NULL,
    installed_at DATETIME(6) NOT NULL,
    PRIMARY KEY (extension_id, version),
    CONSTRAINT fk_core_extension_version FOREIGN KEY (extension_id) REFERENCES core_extension (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_package (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    kind ENUM('core', 'module', 'plugin') NOT NULL,
    component_id VARCHAR(150) CHARACTER SET ascii NULL,
    version VARCHAR(60) CHARACTER SET ascii NULL,
    sha256 CHAR(64) CHARACTER SET ascii NOT NULL,
    size_bytes BIGINT NOT NULL,
    original_name VARCHAR(255) NOT NULL,
    storage_key CHAR(64) CHARACTER SET ascii NOT NULL,
    status ENUM('uploaded', 'validated', 'rejected', 'awaiting_approval', 'approved', 'installing', 'installed', 'failed', 'recovery_required') NOT NULL,
    publisher_key_id VARCHAR(100) NULL,
    manifest JSON NULL,
    validation_report JSON NULL,
    uploaded_by VARCHAR(80) CHARACTER SET ascii NOT NULL,
    uploaded_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_package_storage (storage_key),
    KEY ix_core_package_status (status, uploaded_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Planen är det godkännaren ser. plan_hash binder godkännandet till exakt denna plan.
CREATE TABLE core_installation_plan (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    package_id CHAR(36) CHARACTER SET ascii NOT NULL,
    plan_hash CHAR(64) CHARACTER SET ascii NOT NULL,
    plan MEDIUMTEXT NOT NULL,
    config_revision INT NOT NULL,
    created_at DATETIME(6) NOT NULL,
    created_by VARCHAR(80) CHARACTER SET ascii NOT NULL,
    superseded_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    KEY ix_core_installation_plan_package (package_id),
    CONSTRAINT fk_core_installation_plan_package FOREIGN KEY (package_id) REFERENCES core_package (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_approval (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    plan_id CHAR(36) CHARACTER SET ascii NOT NULL,
    plan_hash CHAR(64) CHARACTER SET ascii NOT NULL,
    package_sha256 CHAR(64) CHARACTER SET ascii NOT NULL,
    approved_by CHAR(36) CHARACTER SET ascii NOT NULL,
    approved_at DATETIME(6) NOT NULL,
    comment VARCHAR(1000) NULL,
    revoked_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    KEY ix_core_approval_plan (plan_id),
    CONSTRAINT fk_core_approval_plan FOREIGN KEY (plan_id) REFERENCES core_installation_plan (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_installation_run (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    plan_id CHAR(36) CHARACTER SET ascii NOT NULL,
    approval_id CHAR(36) CHARACTER SET ascii NOT NULL,
    status ENUM('requested', 'running', 'succeeded', 'failed', 'recovery_required', 'cancelled') NOT NULL,
    requested_by CHAR(36) CHARACTER SET ascii NOT NULL,
    requested_at DATETIME(6) NOT NULL,
    started_at DATETIME(6) NULL,
    finished_at DATETIME(6) NULL,
    last_verified_step VARCHAR(60) NULL,
    error_message VARCHAR(1000) NULL,
    PRIMARY KEY (id),
    KEY ix_core_installation_run_status (status),
    CONSTRAINT fk_core_installation_run_plan FOREIGN KEY (plan_id) REFERENCES core_installation_plan (id),
    CONSTRAINT fk_core_installation_run_approval FOREIGN KEY (approval_id) REFERENCES core_approval (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Journal per steg; läsbar efter en krasch. Innehåller inga hemligheter.
CREATE TABLE core_installation_step (
    id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
    run_id CHAR(36) CHARACTER SET ascii NOT NULL,
    step VARCHAR(60) NOT NULL,
    status ENUM('started', 'succeeded', 'failed', 'skipped') NOT NULL,
    message VARCHAR(1000) NULL,
    occurred_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    KEY ix_core_installation_step_run (run_id, id),
    CONSTRAINT fk_core_installation_step_run FOREIGN KEY (run_id) REFERENCES core_installation_run (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

ALTER TABLE core_installation
    ADD COLUMN maintenance_mode TINYINT(1) NOT NULL DEFAULT 0,
    ADD COLUMN maintenance_reason VARCHAR(300) NULL,
    ADD COLUMN config_revision INT NOT NULL DEFAULT 1,
    ADD COLUMN core_version VARCHAR(60) CHARACTER SET ascii NULL;

INSERT INTO core_permission (permission_key, owner_component, description, is_protected, created_at) VALUES
    ('core.extensions.read', 'core', 'Se lokal paketkatalog, tillägg, planer och installationshistorik.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.module.upload', 'core', 'Ladda upp modulpaket.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.module.validate', 'core', 'Validera modulpaket och ta fram installationsplan.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.module.approve', 'core', 'Godkänna installationsplan för modul.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.module.install', 'core', 'Begära installation av godkänd modulplan.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.module.disable', 'core', 'Stänga av och slå på moduler.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.module.uninstall', 'core', 'Avinstallera moduler (data bevaras).', 1, UTC_TIMESTAMP(6)),
    ('core.packages.plugin.upload', 'core', 'Ladda upp pluginpaket.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.plugin.validate', 'core', 'Validera pluginpaket och ta fram installationsplan.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.plugin.approve', 'core', 'Godkänna installationsplan för plugin.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.plugin.install', 'core', 'Begära installation av godkänd pluginplan.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.plugin.disable', 'core', 'Stänga av och slå på plugins.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.plugin.uninstall', 'core', 'Avinstallera plugins (data bevaras).', 1, UTC_TIMESTAMP(6)),
    ('core.packages.core.upload', 'core', 'Ladda upp Core-releasepaket.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.core.validate', 'core', 'Validera Core-releasepaket.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.core.approve', 'core', 'DANGER: Godkänna uppdatering av Core.', 1, UTC_TIMESTAMP(6)),
    ('core.packages.core.install', 'core', 'DANGER: Begära uppdatering av Core.', 1, UTC_TIMESTAMP(6)),
    ('core.maintenance.manage', 'core', 'Slå på och av underhållsläge.', 1, UTC_TIMESTAMP(6));

INSERT INTO core_permission_grant (id, permission_key, role_id, effect, scope_type, scope_id, created_at)
SELECT UUID(), p.permission_key, r.id, 'allow', 'global', NULL, UTC_TIMESTAMP(6)
FROM core_permission p CROSS JOIN core_role r
WHERE r.role_key = 'core.sysadmin' AND (p.permission_key LIKE 'core.packages.%' OR p.permission_key IN ('core.extensions.read', 'core.maintenance.manage'));

INSERT INTO core_role (id, role_key, name, description, is_system, is_protected, is_danger, created_at) VALUES
    (UUID(), 'core.moduleadmin', 'Moduleadmin', 'Laddar upp, validerar och stänger av/slår på modulpaket. Godkännande och installation är egna rättigheter.', 1, 0, 0, UTC_TIMESTAMP(6)),
    (UUID(), 'core.pluginadmin', 'Pluginadmin', 'Laddar upp, validerar och stänger av/slår på pluginpaket. Godkännande och installation är egna rättigheter.', 1, 0, 0, UTC_TIMESTAMP(6)),
    (UUID(), 'core.update_approver', 'Uppdateringsgodkännare', 'Godkänner och begär installation av modul- och pluginpaket. Core-uppdateringar kräver separat tilldelning.', 1, 0, 0, UTC_TIMESTAMP(6));

INSERT INTO core_permission_grant (id, permission_key, role_id, effect, scope_type, scope_id, created_at)
SELECT UUID(), p.permission_key, r.id, 'allow', 'global', NULL, UTC_TIMESTAMP(6)
FROM core_permission p JOIN core_role r ON
    (r.role_key = 'core.moduleadmin' AND p.permission_key IN ('core.admin.access', 'core.extensions.read', 'core.packages.module.upload', 'core.packages.module.validate', 'core.packages.module.disable'))
 OR (r.role_key = 'core.pluginadmin' AND p.permission_key IN ('core.admin.access', 'core.extensions.read', 'core.packages.plugin.upload', 'core.packages.plugin.validate', 'core.packages.plugin.disable'))
 OR (r.role_key = 'core.update_approver' AND p.permission_key IN ('core.admin.access', 'core.extensions.read', 'core.packages.module.approve', 'core.packages.module.install', 'core.packages.plugin.approve', 'core.packages.plugin.install'));
