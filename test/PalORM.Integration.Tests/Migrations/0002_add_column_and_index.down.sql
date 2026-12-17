-- @pg
DROP INDEX IF EXISTS idx_mig_items_tag;
ALTER TABLE mig_items DROP COLUMN tag;
-- @mysql
DROP INDEX idx_mig_items_tag ON mig_items;
ALTER TABLE mig_items DROP COLUMN tag;
-- @sqlite
DROP INDEX IF EXISTS idx_mig_items_tag;
ALTER TABLE mig_items DROP COLUMN tag;
