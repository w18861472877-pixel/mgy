UPDATE public.app_metric_target
SET "口径说明" = '委外占比 = 委外加工 / 营业收入；目标按用户确认定为 18%',
    "更新时间" = now()
WHERE "指标编码" = 'outsourcing_ratio';
