# 品类关联分析

`dim_product."品类"` 是独立细分维度。按当前主数据重述历史，保留原有产品类别。首次使用先检查 schema。

以下 SQL 在同一业务期间和账号/公司范围的 `vw_sales_profit_base` 上使用；示例按 2026 年，实际查询须替换期间并追加相同权限范围。精确 SKU 优先；不存在精确记录时才回退到非空 SKU2。SKU2 多个不同非空品类标“品类冲突”，只有一种时使用。保留 LEFT JOIN 和未分类，不丢掉销售行。

```sql
WITH category_by_sku2 AS (
  SELECT "SKU2",
         CASE WHEN COUNT(DISTINCT NULLIF(btrim("品类"),'')) > 1 THEN '品类冲突'
              ELSE MAX(NULLIF(btrim("品类"),'')) END AS category
  FROM dim_product
  WHERE NULLIF(btrim("SKU2"),'') IS NOT NULL
  GROUP BY "SKU2"
), classified AS (
  SELECT s.*,
         COALESCE(CASE WHEN p."SKU" IS NOT NULL THEN NULLIF(btrim(p."品类"),'')
                       ELSE c.category END, '未分类') AS 分析品类
  FROM vw_sales_profit_base s
  LEFT JOIN dim_product p ON p."SKU" = s."SKU"
  LEFT JOIN category_by_sku2 c ON c."SKU2" = s."SKU2"
  WHERE substring(s."订单时间",1,4) = '2026'
)
SELECT "产品类别", 分析品类,
       COUNT(*) AS 销售行数,
       SUM("数量") AS 净销量,
       SUM("有效销售收入") AS 收入,
       SUM("利润直接材料") AS 直接材料,
       SUM("利润委外加工") AS 委外加工,
       SUM("利润机加人工") AS 机加人工,
       SUM("利润包装人工") AS 包装人工,
       SUM("利润直接成本") AS 四项直接成本,
       SUM("有效销售收入" - "利润直接成本") AS 可比直接毛利,
       SUM("有效销售收入" - "利润直接成本") /
         NULLIF(SUM("有效销售收入") FILTER (WHERE "利润直接成本" IS NOT NULL),0) AS 可比直接毛利率,
       SUM("有效销售收入") / NULLIF(SUM(SUM("有效销售收入")) OVER (),0) AS 收入占比,
       COUNT(*) FILTER (WHERE "有效销售收入" IS NULL) AS 未定价行数,
       COUNT(*) FILTER (WHERE "利润直接成本" IS NULL) AS 缺成本行数
FROM classified
GROUP BY "产品类别", 分析品类
ORDER BY 收入 DESC NULLS LAST;
```

毛利仅在收入和四项成本均完整的行上可比。收入或成本覆盖不足时不能把可比毛利称为全品类毛利；进一步报告完整行的绝对收入占比。未分类与品类冲突也分别报告绝对收入占比，以免退货与正向销售抵消覆盖缺口。若精确 SKU 重复，先报告主数据重复并停止该关联，不能任取一行。

同环比使用相同分类与范围，比较品类收入、收入占比、可比毛利率及四项单位成本；结构影响需要可比 SKU 的销量、售价和单位成本，不凭品类收入占比单独断言原因。混合单位品类的净销量只作汇总参考，不直接比较件均价；公共制造费用、期间费用和固定成本无可靠分配规则时不按收入比例猜测分摊。

生产关联顺序：入库品名→SKU、产品品号→品号、SKU2→唯一品类。库存先按业务日期和已有库存成本映射得到成品标准成本编码，再匹配 SKU2 的唯一品类。品号同样先按不同非空品类计数、冲突单列。半成品/采购必须有 BOM 或工单映射才能归属品类。所有关联保持事实粒度，核对关联前后行数与数量/金额总额，再将品类趋势与销售、生产或库存的差异联系起来；不同业务金额口径不得混加。
