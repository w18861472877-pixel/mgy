BEGIN;
INSERT INTO dim_labor_rate VALUES ('__bom_constraint_test__','测试','机加人工','元/小时',18,NULL,NULL);
DO $$
BEGIN
  BEGIN
    INSERT INTO dim_labor_rate VALUES ('__bom_constraint_test__','冲突','机加人工','元/小时',20,NULL,NULL);
    RAISE EXCEPTION 'Expected unique violation';
  EXCEPTION WHEN unique_violation THEN NULL; END;
  BEGIN
    INSERT INTO dim_labor_rate VALUES ('__bom_negative__','测试','机加人工','元/小时',-1,NULL,NULL);
    RAISE EXCEPTION 'Expected price constraint';
  EXCEPTION WHEN check_violation THEN NULL; END;
  BEGIN
    INSERT INTO dim_labor_rate VALUES ('__bom_category__','测试','制造费用','元/小时',1,NULL,NULL);
    RAISE EXCEPTION 'Expected category constraint';
  EXCEPTION WHEN check_violation THEN NULL; END;
  BEGIN
    INSERT INTO dim_labor_rate VALUES ('__bom_date__','测试','机加人工','元/小时',1,NULL,'2026-12-01');
    RAISE EXCEPTION 'Expected date constraint';
  EXCEPTION WHEN check_violation THEN NULL; END;
END $$;
INSERT INTO dim_labor_rate VALUES ('__bom_range__','测试','机加人工','元/小时',18,'2026-01-01','2026-02-01');
INSERT INTO dim_labor_rate VALUES ('__bom_range__','测试','机加人工','元/小时',20,'2026-02-01',NULL);
DO $$ BEGIN
  BEGIN
    INSERT INTO dim_labor_rate VALUES ('__bom_range__','测试','机加人工','元/小时',19,'2026-01-15',NULL);
    RAISE EXCEPTION 'Expected overlap constraint';
  EXCEPTION WHEN exclusion_violation THEN NULL; END;
END $$;
INSERT INTO dim_item_route VALUES ('__bom_route__','测试','118','包装','厂内');
DO $$ BEGIN
  BEGIN
    INSERT INTO dim_item_route VALUES ('__bom_route__','不同品名','118','包装','厂内');
    RAISE EXCEPTION 'Expected route unique violation';
  EXCEPTION WHEN unique_violation THEN NULL; END;
END $$;
SET LOCAL ROLE financeapp;
SELECT count(*) AS runtime_can_read FROM app_bom_version;
SELECT NOT has_schema_privilege(current_user,'public','CREATE') AS runtime_still_cannot_create;
ROLLBACK;
