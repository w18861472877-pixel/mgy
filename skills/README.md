# 项目内 AI Skills

本目录是系统调用 AI 时的业务知识唯一来源，不把业务公式、判断标尺或输出范式复制到后端提示词中。

## 渐进披露

1. L1：每次请求读取 `SKILL.md` 的 `name` 与 `description`。
2. L2：宿主每次请求重新读取完整 `SKILL.md`，计算 SHA-256 短版本号，并作为独立系统消息强制注入；模型不能跳过。
3. L3：模型需要字段含义、取值或关联键时，再通过 `list_skill_references` / `read_skill_reference` 读取 `reference/*.md`。

主分析、流式分析、子代理和研报设计都会执行上述加载。文件缺失或正文为空时接口返回 503，不会在无技能约束下生成业务结论。

## 目录

- `mfg-cost-data/SKILL.md`：经营分析方法、公式、SQL 纪律和输出规范。
- `mfg-cost-data/reference/`：表与字段级数据字典，按需披露。
- `mfg-cost-data/pnl.json`：管理利润表/预算页面的确定性配置。
- `slide-design/SKILL.md`：研报幻灯片设计规范（含对比度铁律、图表标签色、禁止 absolute 手摆布局）。
- `slide-design/references/sap-fico-visual-system.md`：SAP FICO 视觉 token 与校验清单。

修改 `SKILL.md` 或参考文档后，下一次 AI 请求立即读取新内容，无需重新编译或重启。权限校验、只读 SQL 限制、密钥保护、对比度/布局校验与自动重试仍由代码负责，不在 Skill 中重复实现细节。
