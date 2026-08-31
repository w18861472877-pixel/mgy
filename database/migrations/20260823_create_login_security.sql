BEGIN;

CREATE TABLE IF NOT EXISTS app_login_security (
    user_id integer PRIMARY KEY REFERENCES app_user(id) ON DELETE CASCADE,
    failed_count integer NOT NULL DEFAULT 0 CHECK (failed_count >= 0),
    window_started_at timestamptz NOT NULL DEFAULT now(),
    locked_until timestamptz,
    last_failed_at timestamptz,
    last_failed_ip text
);

CREATE INDEX IF NOT EXISTS idx_app_login_security_locked
    ON app_login_security(locked_until)
    WHERE locked_until IS NOT NULL;

REVOKE ALL ON TABLE app_login_security FROM PUBLIC;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'financeapp') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE
            ON TABLE app_login_security TO financeapp;
    END IF;
END
$$;

COMMENT ON TABLE app_login_security IS
    '登录失败计数和临时锁定状态；成功登录后清除，避免暴力破解账号密码';

COMMIT;
