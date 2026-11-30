BEGIN;
CREATE TABLE IF NOT EXISTS app_material_unit_price (
 part_no text NOT NULL, name text NOT NULL, specification text NOT NULL, unit text NOT NULL,
 cost_price numeric(24,6) NOT NULL CHECK(cost_price>=0), effective_from date NOT NULL,
 effective_to date CHECK(effective_to>effective_from), source_file text NOT NULL, source_row int NOT NULL,
 PRIMARY KEY(part_no,unit,effective_from)
);
CREATE OR REPLACE VIEW app_material_cost_price AS
SELECT part_no,name,unit,cost_price,cost_price AS gross_price,'模板单价'::text AS invoice_type,
 effective_from,effective_to,''::text AS supplier,''::text AS receipt_no,source_file,source_row
FROM app_material_unit_price
UNION ALL
SELECT part_no,name,unit,cost_price,gross_price,invoice_type,effective_from,effective_to,supplier,receipt_no,source_file,source_row
FROM app_material_purchase_price p
WHERE NOT EXISTS(SELECT 1 FROM app_material_unit_price u WHERE u.part_no=p.part_no AND u.unit=p.unit);
GRANT SELECT,INSERT,DELETE ON app_material_unit_price TO financeapp;
GRANT SELECT ON app_material_cost_price TO financeapp;
COMMIT;
