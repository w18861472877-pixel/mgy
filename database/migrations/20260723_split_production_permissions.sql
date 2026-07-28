-- 将原“生产”权限拆分为“生产成本”(prod)与“委外付款”(outsourcing)。
-- 已有 prod 账号自动补充 outsourcing，确保升级后不丢失原有委外付款访问权。
UPDATE app_user
SET modules = modules || ',outsourcing'
WHERE modules <> 'ALL'
  AND 'prod' = ANY(string_to_array(replace(COALESCE(modules, ''), ' ', ''), ','))
  AND NOT ('outsourcing' = ANY(string_to_array(replace(COALESCE(modules, ''), ' ', ''), ',')));
