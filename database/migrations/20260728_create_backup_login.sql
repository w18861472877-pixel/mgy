\set ON_ERROR_STOP on

-- 运行方式：
-- psql ... -v financebackup_password='替换为强随机密码' -f 20260728_create_backup_login.sql
\if :{?financebackup_password}
\else
  \echo '缺少 financebackup_password；拒绝创建无密码或弱默认密码的备份管理账号。'
  \quit
\endif

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname='finance_backup_operator') THEN
        RAISE EXCEPTION 'finance_backup_operator does not exist; run 20260723_create_backup_restore_role.sql first';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname='financebackup') THEN
        CREATE ROLE financebackup
            LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;
    END IF;
END
$$;

ALTER ROLE financebackup
    LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS
    PASSWORD :'financebackup_password';

SELECT format('REVOKE ALL PRIVILEGES ON DATABASE %I FROM financebackup', current_database()) \gexec
SELECT format('GRANT CONNECT ON DATABASE %I TO financebackup', current_database()) \gexec
REVOKE ALL ON SCHEMA public FROM financebackup;

GRANT finance_backup_operator TO financebackup;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='financeapp') THEN
        REVOKE finance_backup_operator FROM financeapp;
    END IF;
END
$$;

COMMENT ON ROLE financebackup IS
    'Dedicated NOINHERIT login used only by FinanceApi restore drills to SET ROLE finance_backup_operator.';
