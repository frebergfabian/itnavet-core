-- IT-NAVET Core, migration 0002 (leverans B): organisationer, enheter, platser, personer,
-- federerade identiteter, integrationsidentiteter, gruppmappning, delegering och avgränsningar.

CREATE TABLE core_organisation (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    name VARCHAR(200) NOT NULL,
    kind ENUM('municipality', 'company') NOT NULL,
    -- Bolagets plats under kommunen är information, aldrig en åtkomstväg (se AccessRules).
    parent_id CHAR(36) CHARACTER SET ascii NULL,
    organisation_number VARCHAR(20) NULL,
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    deactivated_at DATETIME(6) NULL,
    version INT NOT NULL DEFAULT 1,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_organisation_name (name),
    CONSTRAINT fk_core_organisation_parent FOREIGN KEY (parent_id) REFERENCES core_organisation (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Enheter ligger alltid inom en organisation. path = "/<rot>/.../<id>/" för arv till underenheter.
CREATE TABLE core_organisation_unit (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    organisation_id CHAR(36) CHARACTER SET ascii NOT NULL,
    parent_id CHAR(36) CHARACTER SET ascii NULL,
    name VARCHAR(200) NOT NULL,
    code VARCHAR(50) NULL,
    path VARCHAR(2000) CHARACTER SET ascii NOT NULL,
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    version INT NOT NULL DEFAULT 1,
    PRIMARY KEY (id),
    KEY ix_core_organisation_unit_org (organisation_id, parent_id),
    KEY ix_core_organisation_unit_path (path(255)),
    CONSTRAINT fk_core_organisation_unit_org FOREIGN KEY (organisation_id) REFERENCES core_organisation (id),
    CONSTRAINT fk_core_organisation_unit_parent FOREIGN KEY (parent_id) REFERENCES core_organisation_unit (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_place (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    parent_id CHAR(36) CHARACTER SET ascii NULL,
    kind ENUM('address', 'building', 'floor', 'room') NOT NULL,
    name VARCHAR(200) NOT NULL,
    -- NULL = gemensamt grundregister för hela installationen.
    organisation_id CHAR(36) CHARACTER SET ascii NULL,
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    version INT NOT NULL DEFAULT 1,
    PRIMARY KEY (id),
    KEY ix_core_place_parent (parent_id),
    KEY ix_core_place_org (organisation_id),
    CONSTRAINT fk_core_place_parent FOREIGN KEY (parent_id) REFERENCES core_place (id),
    CONSTRAINT fk_core_place_org FOREIGN KEY (organisation_id) REFERENCES core_organisation (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Personregistret hålls minimalt. Inga personnummer. source anger vem som äger katalogfälten.
CREATE TABLE core_person (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    display_name VARCHAR(200) NOT NULL,
    email VARCHAR(254) NULL,
    phone VARCHAR(50) NULL,
    home_organisation_id CHAR(36) CHARACTER SET ascii NOT NULL,
    home_unit_id CHAR(36) CHARACTER SET ascii NULL,
    source ENUM('local', 'directory') NOT NULL DEFAULT 'local',
    external_source VARCHAR(100) NULL,
    external_id VARCHAR(200) NULL,
    last_synced_at DATETIME(6) NULL,
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    version INT NOT NULL DEFAULT 1,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_person_external (external_source, external_id),
    KEY ix_core_person_org (home_organisation_id, home_unit_id),
    KEY ix_core_person_name (display_name),
    CONSTRAINT fk_core_person_org FOREIGN KEY (home_organisation_id) REFERENCES core_organisation (id),
    CONSTRAINT fk_core_person_unit FOREIGN KEY (home_unit_id) REFERENCES core_organisation_unit (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

ALTER TABLE core_user
    ADD COLUMN person_id CHAR(36) CHARACTER SET ascii NULL AFTER display_name,
    ADD COLUMN account_kind ENUM('local', 'federated') NOT NULL DEFAULT 'local' AFTER person_id,
    ADD CONSTRAINT fk_core_user_person FOREIGN KEY (person_id) REFERENCES core_person (id);

-- Federerade konton länkas på verifierad issuer + stabilt subject, aldrig på e-post eller namn.
CREATE TABLE core_external_identity (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    provider_key VARCHAR(100) CHARACTER SET ascii NOT NULL,
    issuer VARCHAR(500) NOT NULL,
    subject VARCHAR(255) NOT NULL,
    created_at DATETIME(6) NOT NULL,
    last_login_at DATETIME(6) NULL,
    groups_state ENUM('complete', 'missing', 'incomplete') NOT NULL DEFAULT 'missing',
    groups_synced_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_external_identity (issuer(255), subject),
    KEY ix_core_external_identity_user (user_id),
    CONSTRAINT fk_core_external_identity_user FOREIGN KEY (user_id) REFERENCES core_user (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Gruppmedlemskap från senaste fullständiga gruppanspråk. Ersätts helt vid varje inloggning.
CREATE TABLE core_user_external_group (
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    issuer VARCHAR(500) NOT NULL,
    group_id VARCHAR(255) NOT NULL,
    observed_at DATETIME(6) NOT NULL,
    PRIMARY KEY (user_id, issuer(200), group_id(200)),
    CONSTRAINT fk_core_user_external_group_user FOREIGN KEY (user_id) REFERENCES core_user (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE core_service_identity (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    name VARCHAR(200) NOT NULL,
    purpose VARCHAR(1000) NOT NULL,
    owner_user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    expires_at DATETIME(6) NOT NULL,
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_service_identity_name (name),
    CONSTRAINT fk_core_service_identity_owner FOREIGN KEY (owner_user_id) REFERENCES core_user (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Nyckeln visas en gång. Lagras som SHA-256 av en 256-bitars slumpnyckel; prefix för uppslag.
CREATE TABLE core_service_key (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    service_identity_id CHAR(36) CHARACTER SET ascii NOT NULL,
    key_prefix CHAR(12) CHARACTER SET ascii NOT NULL,
    key_hash CHAR(64) CHARACTER SET ascii NOT NULL,
    created_at DATETIME(6) NOT NULL,
    expires_at DATETIME(6) NOT NULL,
    revoked_at DATETIME(6) NULL,
    last_used_at DATETIME(6) NULL,
    PRIMARY KEY (id),
    UNIQUE KEY ux_core_service_key_prefix (key_prefix),
    KEY ix_core_service_key_identity (service_identity_id),
    CONSTRAINT fk_core_service_key_identity FOREIGN KEY (service_identity_id) REFERENCES core_service_identity (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Scope-ID blir text så att även modul-ID (t.ex. se.itnavet.reference) kan användas.
ALTER TABLE core_permission_grant
    DROP CHECK ck_core_permission_grant_principal,
    DROP CHECK ck_core_permission_grant_scope,
    MODIFY scope_id VARCHAR(150) CHARACTER SET ascii NULL,
    ADD COLUMN service_identity_id CHAR(36) CHARACTER SET ascii NULL AFTER user_id,
    ADD KEY ix_core_permission_grant_service (service_identity_id, permission_key),
    ADD CONSTRAINT fk_core_permission_grant_service FOREIGN KEY (service_identity_id) REFERENCES core_service_identity (id),
    ADD CONSTRAINT ck_core_permission_grant_principal2 CHECK (
        (role_id IS NOT NULL) + (user_id IS NOT NULL) + (service_identity_id IS NOT NULL) = 1),
    ADD CONSTRAINT ck_core_permission_grant_scope2 CHECK ((scope_type = 'global') = (scope_id IS NULL));

ALTER TABLE core_role_assignment
    DROP CHECK ck_core_role_assignment_scope,
    MODIFY scope_id VARCHAR(150) CHARACTER SET ascii NULL,
    ADD CONSTRAINT ck_core_role_assignment_scope2 CHECK ((scope_type = 'global') = (scope_id IS NULL));

-- Extern grupp (stabilt ID) kopplad till en avgränsad rolltilldelning. Skyddade roller kan aldrig mappas.
CREATE TABLE core_group_mapping (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    issuer VARCHAR(500) NOT NULL,
    group_id VARCHAR(255) NOT NULL,
    description VARCHAR(500) NOT NULL,
    role_id CHAR(36) CHARACTER SET ascii NOT NULL,
    scope_type ENUM('global', 'organisation', 'organisation_unit', 'module', 'resource') NOT NULL,
    scope_id VARCHAR(150) CHARACTER SET ascii NULL,
    include_descendants TINYINT(1) NOT NULL DEFAULT 0,
    created_at DATETIME(6) NOT NULL,
    created_by CHAR(36) CHARACTER SET ascii NULL,
    PRIMARY KEY (id),
    KEY ix_core_group_mapping_group (issuer(200), group_id(200)),
    CONSTRAINT fk_core_group_mapping_role FOREIGN KEY (role_id) REFERENCES core_role (id),
    CONSTRAINT ck_core_group_mapping_scope CHECK ((scope_type = 'global') = (scope_id IS NULL))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Vad en behörighetsadministratör uttryckligen får dela ut: en permission inom en avgränsning.
CREATE TABLE core_delegation (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    user_id CHAR(36) CHARACTER SET ascii NOT NULL,
    permission_key VARCHAR(150) CHARACTER SET ascii NOT NULL,
    scope_type ENUM('global', 'organisation', 'organisation_unit', 'module', 'resource') NOT NULL,
    scope_id VARCHAR(150) CHARACTER SET ascii NULL,
    include_descendants TINYINT(1) NOT NULL DEFAULT 0,
    created_at DATETIME(6) NOT NULL,
    created_by CHAR(36) CHARACTER SET ascii NULL,
    PRIMARY KEY (id),
    KEY ix_core_delegation_user (user_id, permission_key),
    CONSTRAINT fk_core_delegation_user FOREIGN KEY (user_id) REFERENCES core_user (id),
    CONSTRAINT fk_core_delegation_permission FOREIGN KEY (permission_key) REFERENCES core_permission (permission_key),
    CONSTRAINT ck_core_delegation_scope CHECK ((scope_type = 'global') = (scope_id IS NULL))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

ALTER TABLE core_user_session ADD COLUMN reauthenticated_at DATETIME(6) NULL;

ALTER TABLE core_role ADD COLUMN updated_at DATETIME(6) NULL, ADD COLUMN version INT NOT NULL DEFAULT 1;

INSERT INTO core_permission (permission_key, owner_component, description, is_protected, created_at) VALUES
    ('core.organisations.read', 'core', 'Läsa organisationer och enheter.', 0, UTC_TIMESTAMP(6)),
    ('core.organisations.manage', 'core', 'Skapa och ändra organisationer, bolag och enheter.', 1, UTC_TIMESTAMP(6)),
    ('core.places.read', 'core', 'Läsa platser.', 0, UTC_TIMESTAMP(6)),
    ('core.places.manage', 'core', 'Skapa och ändra platser.', 0, UTC_TIMESTAMP(6)),
    ('core.people.read', 'core', 'Söka och läsa personer.', 0, UTC_TIMESTAMP(6)),
    ('core.people.manage', 'core', 'Skapa och ändra personer.', 0, UTC_TIMESTAMP(6)),
    ('core.people.import', 'core', 'Importera personer från katalogkälla (integrationer).', 0, UTC_TIMESTAMP(6)),
    ('core.users.read', 'core', 'Söka konton i administrationen.', 1, UTC_TIMESTAMP(6)),
    ('core.users.manage', 'core', 'Skapa, inaktivera och aktivera konton.', 1, UTC_TIMESTAMP(6)),
    ('core.roles.read', 'core', 'Läsa roller, rättigheter och behörighetsmatris.', 1, UTC_TIMESTAMP(6)),
    ('core.roles.manage', 'core', 'Skapa och ändra egna roller.', 1, UTC_TIMESTAMP(6)),
    ('core.access.assign', 'core', 'Tilldela roller och rättigheter inom egen delegering.', 1, UTC_TIMESTAMP(6)),
    ('core.access.evaluate', 'core', 'Se effektiv åtkomst med förklaring.', 1, UTC_TIMESTAMP(6)),
    ('core.access.delegate', 'core', 'Ge andra rätt att dela ut rättigheter (delegering).', 1, UTC_TIMESTAMP(6)),
    ('core.access.global', 'core', 'DANGER: Dela ut globala rättigheter och skyddade roller. Kräver förnyad inloggning.', 1, UTC_TIMESTAMP(6)),
    ('core.group_mappings.manage', 'core', 'Koppla externa grupper till rolltilldelningar.', 1, UTC_TIMESTAMP(6)),
    ('core.service_identities.manage', 'core', 'Hantera integrationsidentiteter och deras nycklar.', 1, UTC_TIMESTAMP(6));

INSERT INTO core_permission_grant (id, permission_key, role_id, effect, scope_type, scope_id, created_at)
SELECT UUID(), p.permission_key, r.id, 'allow', 'global', NULL, UTC_TIMESTAMP(6)
FROM core_permission p CROSS JOIN core_role r
WHERE r.role_key = 'core.sysadmin'
  AND p.permission_key IN ('core.organisations.read', 'core.organisations.manage', 'core.places.read', 'core.places.manage',
      'core.users.read', 'core.users.manage', 'core.roles.read', 'core.roles.manage', 'core.access.assign',
      'core.access.evaluate', 'core.access.delegate', 'core.access.global', 'core.group_mappings.manage',
      'core.service_identities.manage');

INSERT INTO core_role (id, role_key, name, description, is_system, is_protected, is_danger, created_at) VALUES
    (UUID(), 'core.permission_admin', 'Behörighetsadministratör',
     'Hanterar roller och tilldelningar inom sin delegerade behörighet. Kan inte ge sig själv eller andra mer än delegeringen.',
     1, 0, 0, UTC_TIMESTAMP(6));

INSERT INTO core_permission_grant (id, permission_key, role_id, effect, scope_type, scope_id, created_at)
SELECT UUID(), p.permission_key, r.id, 'allow', 'global', NULL, UTC_TIMESTAMP(6)
FROM core_permission p CROSS JOIN core_role r
WHERE r.role_key = 'core.permission_admin'
  AND p.permission_key IN ('core.admin.access', 'core.users.read', 'core.roles.read', 'core.access.assign', 'core.access.evaluate');
