BEGIN;
CREATE TEMP TABLE fact_inventory_aging AS SELECT * FROM public.fact_inventory_aging WITH NO DATA;
CREATE TEMP TABLE dim_item_master AS SELECT * FROM public.dim_item_master WITH NO DATA;
CREATE TEMP TABLE dim_inventory_cost_mapping AS SELECT * FROM public.dim_inventory_cost_mapping WITH NO DATA;
CREATE TEMP TABLE fact_finished_goods_inventory AS SELECT * FROM public.fact_finished_goods_inventory WITH NO DATA;
CREATE TEMP TABLE fact_semi_finished_inventory AS SELECT * FROM public.fact_semi_finished_inventory WITH NO DATA;
CREATE TEMP TABLE fact_standard_cost AS SELECT * FROM public.fact_standard_cost WITH NO DATA;
CREATE TEMP TABLE fact_semi_finished_cost AS SELECT * FROM public.fact_semi_finished_cost WITH NO DATA;
CREATE TEMP TABLE dim_product AS SELECT * FROM public.dim_product WITH NO DATA;
INSERT INTO fact_inventory_aging ("品号","品名","日期") SELECT 'MISS-'||i, '缺失品号', '2026-09-01' FROM generate_series(1,12) i;
INSERT INTO fact_inventory_aging ("品号","品名","日期") VALUES ('MISS-1','重复品号另一行','2026-09-02'),('MATCH','已匹配','2026-09-01');
INSERT INTO dim_item_master ("品号","存货分类") VALUES ('MATCH','成品');
CREATE TEMP TABLE actual_aging AS 
        SELECT a.*, '品号信息中未找到该品号' AS "未匹配原因"
        FROM fact_inventory_aging a
        LEFT JOIN dim_item_master i ON i."品号"=btrim(a."品号")
        WHERE COALESCE(btrim(a."仓库"),'')=''
          AND COALESCE(btrim(a."仓库名称"),'')=''
          AND COALESCE(btrim(a."品号"),'')<>''
          AND i."品号" IS NULL
        ORDER BY btrim(a."品号"), a."日期";
DO $$ BEGIN IF (SELECT count(*) FROM actual_aging) <> 13 OR (SELECT count(DISTINCT "品号") FROM actual_aging) <> 12 THEN RAISE EXCEPTION 'Incomplete aging export'; END IF; END $$;
INSERT INTO dim_inventory_cost_mapping ("库存类别","库存品号","标准成本编码","生效日期","状态") VALUES ('成品','F1','C1','2026-09-01','启用'),('半成品','S1','C2','2026-09-01','启用');
INSERT INTO fact_finished_goods_inventory ("品号") VALUES ('F2');
INSERT INTO fact_semi_finished_inventory ("品号") VALUES ('S2');
CREATE TEMP TABLE actual_mapping AS 
        WITH active_mapping AS (
            SELECT btrim("库存类别") AS category,
                   btrim("库存品号") AS inventory_no,
                   btrim("标准成本编码") AS cost_code,
                   "生效日期" AS effective_date
            FROM dim_inventory_cost_mapping
            WHERE COALESCE(btrim("状态"),'启用')='启用'
        ),
        finished_required AS (
            SELECT DISTINCT btrim("品号") AS inventory_no
            FROM fact_finished_goods_inventory
            WHERE COALESCE(btrim("品号"),'')<>''
            UNION
            SELECT DISTINCT btrim(a."品号") AS inventory_no
            FROM fact_inventory_aging a
            LEFT JOIN dim_item_master i ON i."品号"=btrim(a."品号")
            WHERE COALESCE(btrim(a."品号"),'')<>''
              AND COALESCE(i."存货分类",
                    CASE WHEN COALESCE(a."仓库名称",'') LIKE '%成品%' THEN '成品' ELSE '其他' END)='成品'
        ),
        semi_required AS (
            SELECT DISTINCT btrim("品号") AS inventory_no
            FROM fact_semi_finished_inventory
            WHERE COALESCE(btrim("品号"),'')<>''
            UNION
            SELECT DISTINCT btrim(a."品号") AS inventory_no
            FROM fact_inventory_aging a
            LEFT JOIN dim_item_master i ON i."品号"=btrim(a."品号")
            WHERE COALESCE(btrim(a."品号"),'')<>''
              AND COALESCE(i."存货分类",
                    CASE WHEN COALESCE(a."仓库名称",'') LIKE '%半成品%' THEN '半成品' ELSE '其他' END)='半成品'
        )

        SELECT m.category AS "库存类别", m.inventory_no AS "库存品号", m.cost_code AS "标准成本编码",
               m.effective_date::text AS "生效日期", '映射生效日期没有有效成品标准成本' AS "未匹配原因"
        FROM active_mapping m WHERE m.category='成品' AND NOT EXISTS (
            SELECT 1 FROM fact_standard_cost c WHERE btrim(c."SKU2")=m.cost_code
            AND COALESCE(c."状态",'启用')='启用' AND c."生效日期"<=m.effective_date
            AND (c."失效日期" IS NULL OR c."失效日期">m.effective_date))
        UNION ALL
        SELECT m.category, m.inventory_no, m.cost_code, m.effective_date::text, '映射生效日期没有有效半成品标准成本'
        FROM active_mapping m WHERE m.category='半成品' AND NOT EXISTS (
            SELECT 1 FROM fact_semi_finished_cost c WHERE btrim(c."元件品号")=m.cost_code
            AND c."合计" IS NOT NULL AND c."生效日期"<=m.effective_date
            AND (c."失效日期" IS NULL OR c."失效日期">m.effective_date))
        UNION ALL
        SELECT '成品', r.inventory_no, '', '', '事实表品号未维护启用的库存成本映射'
        FROM finished_required r WHERE NOT EXISTS (
            SELECT 1 FROM active_mapping m WHERE m.category='成品' AND m.inventory_no=r.inventory_no)
        UNION ALL
        SELECT '半成品', r.inventory_no, '', '', '事实表品号未维护启用的库存成本映射'
        FROM semi_required r WHERE NOT EXISTS (
            SELECT 1 FROM active_mapping m WHERE m.category='半成品' AND m.inventory_no=r.inventory_no)
        UNION ALL
        SELECT m.category, m.inventory_no, m.cost_code, m.effective_date::text, '成品映射目标未进入SKU2维度'
        FROM active_mapping m WHERE m.category='成品' AND NOT EXISTS (
            SELECT 1 FROM dim_product p WHERE btrim(p."SKU2")=m.cost_code)
        ORDER BY 1, 2, 5;
DO $$ BEGIN IF (SELECT count(DISTINCT "未匹配原因") FROM actual_mapping) <> 4 THEN RAISE EXCEPTION 'Missing mapping reason'; END IF; IF (SELECT count(*) FROM actual_mapping WHERE "库存类别"='半成品') <> 2 THEN RAISE EXCEPTION 'Missing semi mapping rows'; END IF; END $$;
SELECT 'PASS: 12 missing items / 13 rows and all five mapping gap categories';
ROLLBACK;
