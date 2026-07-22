-- 委外工艺单价支持按重量/按件及 SKU 专用价；原有记录保持兼容。
ALTER TABLE public.dim_outsourcing_price
    ADD COLUMN IF NOT EXISTS "品号" text,
    ADD COLUMN IF NOT EXISTS "计价方式" text,
    ADD COLUMN IF NOT EXISTS "失效日期" text,
    ADD COLUMN IF NOT EXISTS "价格版本" text,
    ADD COLUMN IF NOT EXISTS "状态" text,
    ADD COLUMN IF NOT EXISTS "备注" text;

UPDATE public.dim_outsourcing_price
SET "品号"=COALESCE("品号",''),
    "计价方式"=CASE
        WHEN COALESCE(btrim("计价方式"),'')<>'' THEN btrim("计价方式")
        WHEN upper(replace(COALESCE("单位",''),' ','')) IN ('KG','公斤','千克','元/KG') THEN '按重量'
        WHEN upper(replace(COALESCE("单位",''),' ','')) IN ('件','PC','PCS','元/件') THEN '按件'
        ELSE '待配置' END,
    "价格版本"=COALESCE(NULLIF(btrim("价格版本"),''),'OUTSOURCE-INIT'),
    "状态"=COALESCE(NULLIF(btrim("状态"),''),'启用');

ALTER TABLE public.dim_outsourcing_price
    ALTER COLUMN "品号" SET DEFAULT '',
    ALTER COLUMN "计价方式" SET DEFAULT '按重量', ALTER COLUMN "计价方式" SET NOT NULL,
    ALTER COLUMN "价格版本" SET DEFAULT 'OUTSOURCE-INIT', ALTER COLUMN "价格版本" SET NOT NULL,
    ALTER COLUMN "状态" SET DEFAULT '启用', ALTER COLUMN "状态" SET NOT NULL;

ALTER TABLE public.dim_outsourcing_weight
    ADD COLUMN IF NOT EXISTS "品号" text,
    ADD COLUMN IF NOT EXISTS "状态" text,
    ADD COLUMN IF NOT EXISTS "备注" text;

UPDATE public.dim_outsourcing_weight
SET "品号"=COALESCE("品号",''),
    "状态"=COALESCE(NULLIF(btrim("状态"),''),'启用');

ALTER TABLE public.dim_outsourcing_weight
    ALTER COLUMN "品号" SET DEFAULT '',
    ALTER COLUMN "状态" SET DEFAULT '启用', ALTER COLUMN "状态" SET NOT NULL;

CREATE INDEX IF NOT EXISTS idx_outsourcing_price_match
    ON public.dim_outsourcing_price("工艺编号","委外供应商","品号","状态");
CREATE INDEX IF NOT EXISTS idx_outsourcing_weight_sku
    ON public.dim_outsourcing_weight("品号","状态");
CREATE INDEX IF NOT EXISTS idx_outsourcing_weight_name
    ON public.dim_outsourcing_weight("品名","状态");

CREATE OR REPLACE VIEW public.vw_outsourcing_payment_base AS
WITH receipt_base AS (
    SELECT o.*,
           CASE
             WHEN o."验收/退货日" ~ '^\d{8}$' THEN to_date(o."验收/退货日",'YYYYMMDD')
             WHEN o."验收/退货日" ~ '^\d{4}-\d{1,2}-\d{1,2}' THEN to_date(substring(o."验收/退货日",1,10),'YYYY-MM-DD')
             WHEN o."验收/退货日" ~ '^\d{4}/\d{1,2}/\d{1,2}' THEN to_date(substring(o."验收/退货日",1,10),'YYYY/MM/DD')
             ELSE NULL END AS receipt_date
    FROM public.fact_outsourcing_receipt o
), process_names AS (
    SELECT DISTINCT ON ("工艺编号") "工艺编号","项目名称"
    FROM public.dim_outsourcing_price
    WHERE COALESCE(NULLIF(btrim("项目名称"),''),'')<>''
    ORDER BY "工艺编号",to_date("生效日期",'YYYY-MM-DD') DESC
), semi_cost AS (
    SELECT "元件品号",MAX("合计")::float8 AS unit_cost
    FROM public.fact_semi_finished_cost GROUP BY "元件品号"
), matched AS (
    SELECT o.*,
           p."项目名称" AS matched_process_name,p."单价"::float8 AS matched_price,
           p."单位" AS matched_price_unit,p."计价方式" AS matched_pricing_method,
           p."生效日期" AS matched_effective_date,p."价格版本" AS matched_price_version,
           p."品号" AS matched_price_sku,w.unit_weight,c.unit_cost AS scrap_unit_cost,
           pn."项目名称" AS latest_process_name,COALESCE(catalog.catalog_count,0) AS catalog_count,
           catalog.next_effective_date,CASE WHEN o."异动别"='退货' THEN -1 ELSE 1 END AS direction
    FROM receipt_base o
    LEFT JOIN LATERAL (
        SELECT p.* FROM public.dim_outsourcing_price p
        WHERE p."工艺编号"=o."工艺" AND p."委外供应商"=o."委外供应商"
          AND COALESCE(p."状态",'启用')='启用'
          AND (COALESCE(btrim(p."品号"),'')='' OR btrim(p."品号")=btrim(o."品号"))
          AND o.receipt_date IS NOT NULL
          AND to_date(p."生效日期",'YYYY-MM-DD')<=o.receipt_date
          AND (COALESCE(btrim(p."失效日期"),'')='' OR o.receipt_date<to_date(p."失效日期",'YYYY-MM-DD'))
        ORDER BY (COALESCE(btrim(p."品号"),'')<>'') DESC,to_date(p."生效日期",'YYYY-MM-DD') DESC
        LIMIT 1
    ) p ON true
    LEFT JOIN LATERAL (
        SELECT w."重量"::float8 AS unit_weight FROM public.dim_outsourcing_weight w
        WHERE COALESCE(w."状态",'启用')='启用'
          AND ((COALESCE(btrim(w."品号"),'')<>'' AND btrim(w."品号")=btrim(o."品号"))
            OR (COALESCE(btrim(w."品号"),'')='' AND w."品名"=o."品名"))
        ORDER BY (COALESCE(btrim(w."品号"),'')<>'') DESC LIMIT 1
    ) w ON true
    LEFT JOIN LATERAL (
        SELECT COUNT(*)::int AS catalog_count,
               MIN(to_date(cp."生效日期",'YYYY-MM-DD')) FILTER (
                   WHERE o.receipt_date IS NOT NULL AND to_date(cp."生效日期",'YYYY-MM-DD')>o.receipt_date) AS next_effective_date
        FROM public.dim_outsourcing_price cp
        WHERE cp."工艺编号"=o."工艺" AND cp."委外供应商"=o."委外供应商"
          AND COALESCE(cp."状态",'启用')='启用'
          AND (COALESCE(btrim(cp."品号"),'')='' OR btrim(cp."品号")=btrim(o."品号"))
    ) catalog ON true
    LEFT JOIN process_names pn ON pn."工艺编号"=o."工艺"
    LEFT JOIN semi_cost c ON c."元件品号"=o."品号"
), normalized AS (
    SELECT matched.*,
           COALESCE(NULLIF(btrim(matched_pricing_method),''),'按重量') AS pricing_method,
           COALESCE(NULLIF(btrim(matched_price_unit),''),CASE WHEN matched_pricing_method='按件' THEN '件' ELSE 'KG' END) AS pricing_unit,
           COALESCE(matched_price,"委外单价",0)::float8 AS effective_price,
           COALESCE(NULLIF("计价数量",0),"验收/退货数量",0)::float8 AS billing_qty,
           COALESCE("验收/退货数量",0)::float8 AS receipt_qty,
           matched_price IS NOT NULL AS price_matched
    FROM matched
)
SELECT normalized.*,
       COALESCE(matched_process_name,latest_process_name,"工艺"::text) AS process_name,
       CASE WHEN matched_price IS NULL THEN '单据价兜底'
            WHEN COALESCE(btrim(matched_price_sku),'')<>'' THEN 'SKU专用价格'
            ELSE '工艺通用价格' END AS price_source,
       CASE WHEN pricing_method='按件' THEN billing_qty
            WHEN pricing_method='按重量' THEN COALESCE(unit_weight,0)*billing_qty ELSE 0 END::float8 AS charge_quantity,
       CASE WHEN pricing_method='按重量' THEN COALESCE(unit_weight,0)*billing_qty ELSE 0 END::float8 AS charge_weight,
       (pricing_method='按重量') AS weight_required,
       (pricing_method='按重量' AND unit_weight IS NULL) AS weight_missing,
       (pricing_method IN ('按重量','按件')) AS method_supported,
       (direction*CASE WHEN pricing_method='按件' THEN billing_qty
                       WHEN pricing_method='按重量' THEN COALESCE(unit_weight,0)*billing_qty ELSE 0 END*effective_price)::float8 AS payable
FROM normalized;
