BEGIN;

ALTER TABLE fact_payroll
    ADD COLUMN IF NOT EXISTS "用工性质" text NOT NULL DEFAULT '正式员工';

UPDATE fact_payroll
SET "用工性质" = '正式员工'
WHERE COALESCE(btrim("用工性质"), '') = '';

UPDATE fact_payroll
SET "用工性质" = '劳务派遣'
WHERE btrim("用工性质") IN ('派遣用工', '派遣员工');

COMMENT ON COLUMN fact_payroll."用工性质" IS '人员用工来源：正式员工、劳务派遣、临时用工或其他';

COMMIT;
