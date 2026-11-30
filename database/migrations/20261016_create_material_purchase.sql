BEGIN;
CREATE TABLE IF NOT EXISTS app_material_purchase_receipt (
    receipt_no text PRIMARY KEY CHECK(btrim(receipt_no)<>''),
    part_no text NOT NULL CHECK(btrim(part_no)<>''),
    name text NOT NULL, specification text NOT NULL, unit text NOT NULL CHECK(btrim(unit)<>''),
    purchase_date date NOT NULL, receipt_date date NOT NULL, supplier text NOT NULL,
    currency text NOT NULL, exchange_rate numeric NOT NULL CHECK(exchange_rate>0),
    quantity numeric NOT NULL CHECK(quantity>0), gross_price numeric NOT NULL CHECK(gross_price>=0),
    net_amount numeric NOT NULL CHECK(net_amount>=0), tax_amount numeric NOT NULL CHECK(tax_amount>=0),
    gross_amount numeric NOT NULL CHECK(gross_amount>=0),
    invoice_type text NOT NULL CHECK(invoice_type IN ('专票','普票')),
    cost_price numeric(24,6) NOT NULL CHECK(cost_price>=0),
    source_file text NOT NULL, source_row integer NOT NULL CHECK(source_row>0),
    file_sha256 text NOT NULL, imported_at timestamptz NOT NULL DEFAULT now(), imported_by text NOT NULL,
    CHECK(abs(net_amount+tax_amount-gross_amount)<=0.02),
    CHECK((invoice_type='专票' AND tax_amount>0) OR (invoice_type='普票' AND tax_amount=0)),
    CHECK(cost_price=round(CASE WHEN invoice_type='专票' THEN net_amount ELSE gross_amount END/quantity,6))
);
CREATE INDEX IF NOT EXISTS ix_material_purchase_part_date
    ON app_material_purchase_receipt(part_no,unit,purchase_date DESC,receipt_date DESC,receipt_no DESC);
-- Only the last receipt on each purchase date sets a price. Unchanged cost/tax treatment has no new version.
CREATE OR REPLACE VIEW app_material_purchase_price AS
WITH ranked AS (
    SELECT r.*,row_number() OVER(PARTITION BY part_no,unit,purchase_date ORDER BY receipt_date DESC,receipt_no COLLATE "C" DESC) AS priority
    FROM app_material_purchase_receipt r
), daily AS (
    SELECT *,lag(cost_price) OVER w AS previous_cost,lag(invoice_type) OVER w AS previous_invoice
    FROM ranked WHERE priority=1
    WINDOW w AS (PARTITION BY part_no,unit ORDER BY purchase_date)
), changes AS (
    SELECT * FROM daily WHERE cost_price IS DISTINCT FROM previous_cost OR invoice_type IS DISTINCT FROM previous_invoice
)
SELECT receipt_no,part_no,name,specification,unit,purchase_date AS effective_from,
    lead(purchase_date) OVER(PARTITION BY part_no,unit ORDER BY purchase_date) AS effective_to,
    receipt_date,supplier,currency,exchange_rate,quantity,gross_price,net_amount,tax_amount,gross_amount,
    invoice_type,cost_price,source_file,source_row,imported_at,imported_by
FROM changes;
COMMENT ON TABLE app_material_purchase_receipt IS 'BOM材料进货取价来源；按已确认ERP税额规则区分专普票；仅接收已审核验收行';
COMMENT ON VIEW app_material_purchase_price IS '按采购日期留存成本价历史；同日取验收日期/进货单号最后一笔；相同成本价和票种不新增版本';
REVOKE ALL ON app_material_purchase_receipt,app_material_purchase_price FROM PUBLIC;
GRANT SELECT,INSERT ON app_material_purchase_receipt TO financeapp;
GRANT SELECT ON app_material_purchase_price TO financeapp;
COMMIT;
