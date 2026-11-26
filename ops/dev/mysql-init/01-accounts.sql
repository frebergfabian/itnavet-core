-- Utvecklingskonton. Samma uppdelning som i drift (docs/operations/debian-install.md):
--   itnavet_migrator  kör migrationer och sätter tabellrättigheter (DDL + GRANT OPTION på databasen)
--   itnavet_app       runtimekontot; får endast tabellrättigheter som migrate sätter, aldrig DDL
CREATE DATABASE IF NOT EXISTS itnavet CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
CREATE USER IF NOT EXISTS 'itnavet_migrator'@'%' IDENTIFIED BY 'dev-only-migrator-password';
GRANT ALL PRIVILEGES ON itnavet.* TO 'itnavet_migrator'@'%' WITH GRANT OPTION;
CREATE USER IF NOT EXISTS 'itnavet_app'@'%' IDENTIFIED BY 'dev-only-app-password';
