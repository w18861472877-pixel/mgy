BEGIN;

INSERT INTO dim_labor_activity(
    "工时去向编码", "工时去向", "成本归属", "计入机加作业效率分母", "直接产出", "排序", "说明")
VALUES
    ('PACKAGING_NORMAL', '包装组本组正常生产', '成品包装人工', false, true, 15, '包装组正常生产工时，归入成品包装人工')
ON CONFLICT ("工时去向编码") DO UPDATE SET
    "工时去向" = EXCLUDED."工时去向",
    "成本归属" = EXCLUDED."成本归属",
    "计入机加作业效率分母" = EXCLUDED."计入机加作业效率分母",
    "直接产出" = EXCLUDED."直接产出",
    "排序" = EXCLUDED."排序",
    "说明" = EXCLUDED."说明";

UPDATE fact_labor_allocation
SET "工时去向编码" = 'PACKAGING_NORMAL'
WHERE btrim("来源分组") = '包装组'
  AND "工时去向编码" = 'MACHINING_NORMAL';

COMMIT;
