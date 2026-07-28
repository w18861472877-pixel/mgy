-- 将“查看原始明细”与“导入/重算写操作”拆分。
-- 旧 dataio 账号自动补充 detailview，升级后保留原有查看能力；
-- 新账号可以只授予 detailview，从而只读查询和导出，不获得写权限。
UPDATE app_user
SET modules = modules || ',detailview'
WHERE modules <> 'ALL'
  AND 'dataio' = ANY(string_to_array(replace(COALESCE(modules, ''), ' ', ''), ','))
  AND NOT ('detailview' = ANY(string_to_array(replace(COALESCE(modules, ''), ' ', ''), ',')));
