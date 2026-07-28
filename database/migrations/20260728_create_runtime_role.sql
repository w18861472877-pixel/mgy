\set ON_ERROR_STOP on

-- 运行方式：
-- psql ... -v financeapp_password='替换为强随机密码' -f 20260728_create_runtime_role.sql
\if :{?financeapp_password}
\else
  \echo '缺少 financeapp_password；拒绝创建无密码或弱默认密码的运行账号。'
  \quit
\endif

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname='financeapp') THEN
        CREATE ROLE financeapp
            LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;
    END IF;
END
$$;

ALTER ROLE financeapp
    LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS
    PASSWORD :'financeapp_password';

-- 运行账号不是数据库/架构/业务对象所有者，只保留连接、临时对象和业务数据读写能力。
SELECT format('REVOKE ALL PRIVILEGES ON DATABASE %I FROM financeapp', current_database()) \gexec
SELECT format('GRANT CONNECT,TEMPORARY ON DATABASE %I TO financeapp', current_database()) \gexec
REVOKE ALL ON SCHEMA public FROM financeapp;
GRANT USAGE ON SCHEMA public TO financeapp;

REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA public FROM financeapp;
REVOKE ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA public FROM financeapp;
GRANT SELECT ON ALL TABLES IN SCHEMA public TO financeapp;
GRANT USAGE,SELECT,UPDATE ON ALL SEQUENCES IN SCHEMA public TO financeapp;

DO $$
DECLARE
    object_name text;
BEGIN
    FOR object_name IN
        SELECT format('%I.%I', namespace.nspname, object.relname)
        FROM pg_class object
        JOIN pg_namespace namespace ON namespace.oid=object.relnamespace
        WHERE namespace.nspname='public' AND object.relkind IN ('r','p')
    LOOP
        EXECUTE format(
            'GRANT SELECT,INSERT,UPDATE,DELETE,TRUNCATE ON TABLE %s TO financeapp',
            object_name);
    END LOOP;
END
$$;

-- 后续由迁移管理员创建的对象也自动授予相同运行权限，但不转移所有权。
ALTER DEFAULT PRIVILEGES IN SCHEMA public
    GRANT SELECT ON TABLES TO financeapp;
ALTER DEFAULT PRIVILEGES IN SCHEMA public
    GRANT USAGE,SELECT,UPDATE ON SEQUENCES TO financeapp;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='finance_ai_reader') THEN
        GRANT finance_ai_reader TO financeapp;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='finance_backup_operator') THEN
        REVOKE finance_backup_operator FROM financeapp;
    END IF;
END
$$;
