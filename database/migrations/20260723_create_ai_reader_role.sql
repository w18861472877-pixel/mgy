-- AI 只读 SQL 必须在无登录、非超级用户、无继承权限的专用角色下执行。
-- 应用连接账号只负责创建按当前用户数据范围过滤后的临时视图，
-- 随后 SET LOCAL ROLE 到本角色；本角色只获得这些临时视图的 SELECT 权限。
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'finance_ai_reader') THEN
        CREATE ROLE finance_ai_reader
            NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;
    END IF;
END
$$;

ALTER ROLE finance_ai_reader
    NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;

DO $$
DECLARE
    parent_role name;
BEGIN
    FOR parent_role IN
        SELECT parent.rolname
        FROM pg_auth_members membership
        JOIN pg_roles parent ON parent.oid = membership.roleid
        JOIN pg_roles member ON member.oid = membership.member
        WHERE member.rolname = 'finance_ai_reader'
    LOOP
        EXECUTE format('REVOKE %I FROM finance_ai_reader', parent_role);
    END LOOP;
END
$$;

REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA public FROM finance_ai_reader;
REVOKE ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA public FROM finance_ai_reader;
REVOKE ALL PRIVILEGES ON ALL FUNCTIONS IN SCHEMA public FROM finance_ai_reader;

-- 云端安装脚本使用 financeapp 作为应用连接账号。允许它主动降权到
-- finance_ai_reader；该角色本身没有登录、继承或业务对象权限。
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'financeapp') THEN
        GRANT finance_ai_reader TO financeapp;
    END IF;
END
$$;

COMMENT ON ROLE finance_ai_reader IS
    'NOLOGIN role used only by the FinanceApi AI SQL sandbox after scoped temporary views are created.';
