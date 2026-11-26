-- Referensmodulens egen tabell. Endast tabeller med prefixet reference_.
CREATE TABLE reference_note (
    id CHAR(36) CHARACTER SET ascii NOT NULL,
    organisation_id CHAR(36) CHARACTER SET ascii NOT NULL,
    text VARCHAR(500) NOT NULL,
    created_by CHAR(36) CHARACTER SET ascii NULL,
    created_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    KEY ix_reference_note_org (organisation_id, created_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
