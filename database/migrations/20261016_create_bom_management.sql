BEGIN;
CREATE EXTENSION IF NOT EXISTS btree_gist;
-- Extension functions must follow the existing AI database isolation policy.
DO $$
DECLARE routine text;
BEGIN
    FOR routine IN
        SELECT p.oid::regprocedure::text
        FROM pg_proc p
        JOIN pg_depend d ON d.classid='pg_proc'::regclass AND d.objid=p.oid AND d.deptype='e'
        JOIN pg_extension e ON e.oid=d.refobjid AND e.extname='btree_gist'
    LOOP
        EXECUTE 'REVOKE ALL ON FUNCTION ' || routine || ' FROM PUBLIC';
        EXECUTE 'GRANT EXECUTE ON FUNCTION ' || routine || ' TO financeapp';
    END LOOP;
END $$;
CREATE TABLE IF NOT EXISTS dim_labor_rate (
    "工艺编号" text NOT NULL CHECK (btrim("工艺编号")<>''),
    "项目名称" text NOT NULL CHECK (btrim("项目名称")<>''),
    "人工类别" text NOT NULL CHECK ("人工类别" IN ('机加人工','包装人工')),
    "单位" text NOT NULL CHECK ("单位"='元/小时'),
    "单价" numeric NOT NULL CHECK ("单价">=0 AND "单价" NOT IN ('NaN'::numeric,'Infinity'::numeric)),
    "生效日期" date,
    "失效日期" date,
    CHECK ("失效日期" IS NULL OR ("生效日期" IS NOT NULL AND "失效日期">"生效日期")),
    UNIQUE NULLS NOT DISTINCT ("工艺编号","生效日期"),
    EXCLUDE USING gist ("工艺编号" WITH =, daterange("生效日期","失效日期",'[)') WITH &&) WHERE ("生效日期" IS NOT NULL)
);
COMMENT ON TABLE dim_labor_rate IS '工序人工费率；元/小时；生效日期为空表示待补全，不能用于正式核价';
CREATE TABLE IF NOT EXISTS dim_item_route (
    "品号" text NOT NULL CHECK (btrim("品号")<>''),
    "品名" text,
    "工艺编号" text NOT NULL CHECK (btrim("工艺编号")<>''),
    "项目名称" text NOT NULL CHECK (btrim("项目名称")<>''),
    "工艺类型" text NOT NULL CHECK ("工艺类型" IN ('厂内','委外')),
    PRIMARY KEY ("品号","工艺编号","工艺类型")
);
COMMENT ON TABLE dim_item_route IS '品号工艺路线；同一品号/工艺编号/工艺类型只允许一条记录';
CREATE TABLE IF NOT EXISTS app_bom_version (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    part_no text NOT NULL CHECK (btrim(part_no)<>''),
    product_name text NOT NULL,
    version integer NOT NULL CHECK (version>0),
    status text NOT NULL DEFAULT '草稿' CHECK (status IN ('草稿','已归档')),
    lines jsonb NOT NULL CHECK (jsonb_typeof(lines)='array' AND jsonb_array_length(lines)>0),
    content_hash text NOT NULL,
    source_file text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    created_by text NOT NULL,
    updated_at timestamptz,
    updated_by text,
    UNIQUE (part_no,version),
    UNIQUE (part_no,content_hash)
);
COMMENT ON TABLE app_bom_version IS 'BOM 草稿版本；不可通过通用明细导入维护，不参与已发布标准成本';
GRANT SELECT,INSERT,UPDATE,DELETE,TRUNCATE ON dim_labor_rate,dim_item_route TO financeapp;
GRANT SELECT,INSERT,UPDATE ON app_bom_version TO financeapp;
GRANT USAGE,SELECT ON SEQUENCE app_bom_version_id_seq TO financeapp;
COMMIT;
