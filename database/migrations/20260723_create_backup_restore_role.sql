-- 恢复演练需要创建和删除一次性数据库，但应用账号不应成为超级用户，
-- 也不应永久持有 CREATEDB 属性。专用 NOLOGIN 角色只在恢复演练连接中显式 SET ROLE。
\set source_database :DBNAME

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'finance_backup_operator') THEN
        CREATE ROLE finance_backup_operator
            NOLOGIN NOSUPERUSER CREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;
    END IF;
END
$$;

ALTER ROLE finance_backup_operator
    NOLOGIN NOSUPERUSER CREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;

DO $$
DECLARE
    parent_role name;
BEGIN
    FOR parent_role IN
        SELECT parent.rolname
        FROM pg_auth_members membership
        JOIN pg_roles parent ON parent.oid = membership.roleid
        JOIN pg_roles member ON member.oid = membership.member
        WHERE member.rolname = 'finance_backup_operator'
    LOOP
        EXECUTE format('REVOKE %I FROM finance_backup_operator', parent_role);
    END LOOP;
END
$$;

REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA public FROM finance_backup_operator;
REVOKE ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA public FROM finance_backup_operator;
REVOKE ALL PRIVILEGES ON ALL FUNCTIONS IN SCHEMA public FROM finance_backup_operator;

-- 日常运行账号不得继承或切换到建库角色。恢复演练使用独立登录账号，
-- 由 20260728_create_backup_login.sql 配置，并通过 Backup:AdminConnectionString 使用。
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'financeapp') THEN
        REVOKE finance_backup_operator FROM financeapp;
    END IF;
END
$$;

COMMENT ON ROLE finance_backup_operator IS
    'NOLOGIN CREATEDB role assumed only while FinanceApi creates or drops an isolated restore-drill database.';

-- 某些从 PostgreSQL 旧版本升级的集群仍由 postgres 拥有 template0.public，
-- 非超级用户创建的演练库因而无法在 public schema 建表。创建专用空白模板，
-- 并使用 pg_database_owner 让每个克隆库的实际所有者自动拥有 public schema。
SELECT 'CREATE DATABASE finance_restore_template TEMPLATE template0'
WHERE NOT EXISTS (
    SELECT 1 FROM pg_database WHERE datname = 'finance_restore_template'
)
\gexec

ALTER DATABASE finance_restore_template WITH ALLOW_CONNECTIONS true;
\connect finance_restore_template

ALTER SCHEMA public OWNER TO pg_database_owner;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE, CREATE ON SCHEMA public TO finance_backup_operator;

\connect :source_database
ALTER DATABASE finance_restore_template WITH IS_TEMPLATE true;
ALTER DATABASE finance_restore_template WITH ALLOW_CONNECTIONS false;
