BEGIN;

ALTER TABLE IF EXISTS fact_labor_allocation
    ADD COLUMN IF NOT EXISTS "用工性质" text NOT NULL DEFAULT '正式员工';

UPDATE fact_labor_allocation
SET "用工性质" = '正式员工'
WHERE COALESCE(btrim("用工性质"), '') = '';

UPDATE fact_labor_allocation
SET "用工性质" = '劳务派遣'
WHERE btrim("用工性质") IN ('派遣用工', '派遣员工');

ALTER TABLE IF EXISTS fact_labor_allocation
    DROP CONSTRAINT IF EXISTS ck_labor_allocation_employment_type;

ALTER TABLE IF EXISTS fact_labor_allocation
    ADD CONSTRAINT ck_labor_allocation_employment_type
    CHECK (btrim("用工性质") <> '');

COMMIT;
