BEGIN;

UPDATE public.dim_expense_structure
SET "费用类别" = '变动费用'
WHERE "一级科目" = '营业税金及附加'
  AND "二级科目" IN ('附加税', '印花税', '其他税费');

UPDATE public.dim_expense_structure
SET "费用类别" = '固定费用'
WHERE "一级科目" = '财务费用'
  AND "二级科目" = '手续费';

DO $$
BEGIN
    IF (SELECT COUNT(*)
        FROM public.dim_expense_structure
        WHERE "一级科目" = '营业税金及附加'
          AND "二级科目" IN ('附加税', '印花税', '其他税费')
          AND "费用类别" = '变动费用') <> 3 THEN
        RAISE EXCEPTION '营业税金及附加费用结构分类不完整';
    END IF;

    IF (SELECT COUNT(*)
        FROM public.dim_expense_structure
        WHERE "一级科目" = '财务费用'
          AND "二级科目" = '手续费'
          AND "费用类别" = '固定费用') <> 1 THEN
        RAISE EXCEPTION '财务费用结构分类不完整';
    END IF;
END $$;

COMMIT;
