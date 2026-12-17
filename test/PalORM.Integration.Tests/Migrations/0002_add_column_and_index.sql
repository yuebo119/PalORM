ALTER TABLE mig_items ADD COLUMN tag VARCHAR(50);
CREATE INDEX idx_mig_items_tag ON mig_items (tag);
