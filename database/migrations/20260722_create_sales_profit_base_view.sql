-- 经营概览、本量利和 SKU 盈利的统一销售盈利底表。
-- 已有收入与四项成本均保留事实快照；仅在收入快照为空时运行时补算。
CREATE OR REPLACE VIEW vw_sales_profit_base AS
WITH sales_base AS (
    SELECT s.*,
           CASE
               WHEN s."订单时间" ~ '^\d{8}$' THEN to_date(s."订单时间",'YYYYMMDD')
               WHEN s."订单时间" ~ '^\d{4}-\d{1,2}-\d{1,2}' THEN to_date(substring(s."订单时间",1,10),'YYYY-MM-DD')
               WHEN s."订单时间" ~ '^\d{4}/\d{1,2}/\d{1,2}' THEN to_date(substring(s."订单时间",1,10),'YYYY/MM/DD')
               WHEN s."订单时间" ~ '^\d{4}-\d{1,2}$' THEN to_date(s."订单时间"||'-01','YYYY-MM-DD')
               ELSE NULL
           END AS sale_date
    FROM fact_sales s
), matched AS (
    SELECT b.*,
           COALESCE(px.unit_price,p2.unit_price) AS baseline_price,
           COALESCE(px.price_version,p2.price_version) AS baseline_price_version,
           CASE WHEN px.unit_price IS NOT NULL THEN 'SKU'
                WHEN p2.unit_price IS NOT NULL THEN 'SKU2'
                ELSE NULL END AS baseline_match_level,
           std.cost_version AS matched_standard_cost_version
    FROM sales_base b
    LEFT JOIN LATERAL (
        SELECT p."未税单价"::numeric AS unit_price, COALESCE(p."价格版本",'') AS price_version
        FROM dim_product_price p
        WHERE p."SKU"=b."SKU"
          AND p."公司" IN (b."公司",'全部','all')
          AND COALESCE(p."状态",'启用')='启用'
          AND b.sale_date IS NOT NULL
          AND p."生效日期"<=b.sale_date
          AND (p."失效日期" IS NULL OR b.sale_date<p."失效日期")
        ORDER BY CASE WHEN p."公司"=b."公司" THEN 0 ELSE 1 END, p."生效日期" DESC
        LIMIT 1
    ) px ON true
    LEFT JOIN LATERAL (
        SELECT p."未税单价"::numeric AS unit_price, COALESCE(p."价格版本",'') AS price_version
        FROM dim_product_price p
        WHERE px.unit_price IS NULL
          AND COALESCE(NULLIF(btrim(b."SKU2"),''),'')<>''
          AND p."SKU2"=b."SKU2"
          AND p."公司" IN (b."公司",'全部','all')
          AND COALESCE(p."状态",'启用')='启用'
          AND b.sale_date IS NOT NULL
          AND p."生效日期"<=b.sale_date
          AND (p."失效日期" IS NULL OR b.sale_date<p."失效日期")
          AND NOT EXISTS (
              SELECT 1 FROM dim_product_price q
              WHERE q."SKU2"=b."SKU2"
                AND q."公司" IN (b."公司",'全部','all')
                AND COALESCE(q."状态",'启用')='启用'
                AND q."生效日期"<=b.sale_date
                AND (q."失效日期" IS NULL OR b.sale_date<q."失效日期")
                AND q."未税单价"<>p."未税单价")
        ORDER BY CASE WHEN p."公司"=b."公司" THEN 0 ELSE 1 END, p."生效日期" DESC
        LIMIT 1
    ) p2 ON true
    LEFT JOIN LATERAL (
        SELECT COALESCE(c."成本版本",'') AS cost_version
        FROM fact_standard_cost c
        WHERE c."SKU2"=b."SKU2"
          AND COALESCE(c."状态",'启用')='启用'
          AND b.sale_date IS NOT NULL
          AND c."生效日期"<=b.sale_date
          AND (c."失效日期" IS NULL OR b.sale_date<c."失效日期")
        ORDER BY c."生效日期" DESC
        LIMIT 1
    ) std ON true
)
SELECT
    "订单时间","SKU","SKU2","产品类别","公司","数量",
    "原单价","折扣","销售单价","销售价格",
    "直接材料","委外加工","机加人工","包装人工",
    "收入来源","价格版本","价格匹配状态","成本版本","成本匹配状态",
    sale_date AS "销售日期",
    CASE WHEN "销售价格" IS NOT NULL THEN "销售价格"
         WHEN "销售单价" IS NOT NULL AND "数量" IS NOT NULL THEN "销售单价"*"数量"
         WHEN baseline_price IS NOT NULL AND "数量" IS NOT NULL THEN baseline_price*"数量"
         ELSE NULL END AS "有效销售收入",
    CASE WHEN "销售价格" IS NOT NULL AND COALESCE("数量",0)<>0 THEN "销售价格"/"数量"
         WHEN "销售价格" IS NOT NULL THEN COALESCE("销售单价",0)
         WHEN "销售单价" IS NOT NULL THEN "销售单价"
         ELSE baseline_price END AS "有效销售单价",
    CASE WHEN "销售价格" IS NOT NULL THEN COALESCE(NULLIF(btrim("收入来源"),''),'历史导入')
         WHEN "销售单价" IS NOT NULL AND "数量" IS NOT NULL THEN '成交单价运行时补算'
         WHEN baseline_price IS NOT NULL AND "数量" IS NOT NULL THEN '价格表运行时补算'
         ELSE '未定价' END AS "有效收入来源",
    CASE WHEN "销售价格" IS NOT NULL AND COALESCE("数量",0)<>0 AND "销售价格"=0 THEN '零收入待核对'
         WHEN "销售价格" IS NOT NULL THEN '有效收入快照'
         WHEN "销售单价" IS NOT NULL AND "数量" IS NOT NULL THEN '成交单价运行时补算'
         WHEN baseline_price IS NOT NULL AND "数量" IS NOT NULL THEN '价格表运行时补算'
         ELSE '未定价' END AS "收入计算状态",
    baseline_price AS "收入基准价格",
    baseline_price_version AS "收入价格版本",
    COALESCE(baseline_match_level,'未匹配') AS "收入价格匹配层级",
    "直接材料" AS "利润直接材料",
    "委外加工" AS "利润委外加工",
    "机加人工" AS "利润机加人工",
    "包装人工" AS "利润包装人工",
    CASE WHEN "直接材料" IS NULL OR "委外加工" IS NULL OR "机加人工" IS NULL OR "包装人工" IS NULL
         THEN NULL ELSE "直接材料"+"委外加工"+"机加人工"+"包装人工" END AS "利润直接成本",
    CASE WHEN "直接材料" IS NULL OR "委外加工" IS NULL OR "机加人工" IS NULL OR "包装人工" IS NULL
         THEN '成本快照缺失' ELSE '有效成本快照' END AS "成本快照状态",
    matched_standard_cost_version AS "匹配标准成本版本",
    CASE WHEN matched_standard_cost_version IS NULL THEN '未匹配标准成本' ELSE '已匹配标准成本' END AS "标准成本匹配状态"
FROM matched;
