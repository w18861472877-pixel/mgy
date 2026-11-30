# 财务经营分析系统 · AI 接手必读

## 2026-10-26 当前后端：人工必须匹配工艺路线

已发布 `bom-route-labor-20261026-v1`。人工以本品号工艺路线的“厂内”工序为唯一计算入口，逐工序匹配本品号单位工时，并同时按工艺编号、工序名称匹配有效人工费率。路线外工时不生成可计费人工明细；路线有工序但缺工时/费率继续报待补全。重复相同路线只计一次，同名多工艺编号仍提示冲突，不能任意取费率。

此规则替代之前“路线外工时也计入”的旧规则；不采用本级累计工时覆盖下级算法。C1410-01是无自身工艺的汇总层，继续汇总下级有效路线成本。

本机已重启。C1410-01（2C14100001，V1，2026-10-26）按用户已更新数据复算：本级人工0，下级已知人工29.410556元，30条已计价工序均匹配厂内路线；原47.675556中的18.265元路线外人工已剔除，逐笔工时×费率独立复算一致，缺项保留。

本机及Linux纯回归检查通过，新增覆盖无路线/路线外工时不计费、匹配工艺编号、重复/冲突路线及缺工时。云端API权限和销售/SKU健康验证通过；云端当前无BOM业务版本，因此未执行真实C1410云端试算，未同步本机业务数据。前端及历史标准成本/销售成本未改。

后端SHA256：`59d35a1741915dad6ec40f60690c6e678eab2021ffa4c19db98ac52074d4cdd4`。前端保持 `3f52d672c3dcf7871ca6a8478037696764b2b4fff6c8a733e0edd6d2786f4631`。备份：`/var/backups/finance-system/bom-route-labor-20261026-v1/`；回滚：`bash /tmp/finance-bom-route-labor-20261026-v1/rollback.sh`。


## 2026-10-26 当前前端：单个成本与组成成本分列

已发布 `bom-single-cost-20261026-v1`。成本结果、半成品成本及人工/委外/追溯明细均采用该品号单个口径。主表列为材料成本（单个）、人工成本（单个）、委外加工成本（单个）、单个合计，并新增“组成成本”。组成成本为未提前舍入的单个合计乘本层组成用量，最终保留6位。组成用量不再混入单个成本；根行组成用量按1显示。

单位化同时去除全部祖先用量。材料/人工金额以累计常规用量还原，委外以累计含损耗用量还原，避免祖先损耗污染半成品单价；子层损耗仍留在该半成品单个的子层成本中。主件原核算汇总及原损耗算法不变，因此组成成本列是单个×本层用量的独立列，不能把父子行再次求和。单件列保留6位，组成成本使用舍入前金额，可能有微小显示舍入差。

缺项继续显示已知单个金额和待补全明细。累计用量为零时不能从本次未取价的贡献金额推断单价，明确显示“单个成本未核算”，组成成本为0。本次不向现有半成品成本库写回价格。

前端构建、原视图检查、12项层级/舍入及9项单个/组成成本检查通过；11项真实浏览器检查通过，包括用量2的行单个/组成分列和全部标签、移动端布局。本机示例材料6.63×2=组成13.26，原主件已知13.56不变。

前端SHA256：`3f52d672c3dcf7871ca6a8478037696764b2b4fff6c8a733e0edd6d2786f4631`。云端资源指纹、服务与数据库健康已验证；后端及业务数据未改。备份：`/var/backups/finance-system/bom-single-cost-20261026-v1/frontend.tgz`；回滚：`bash /tmp/finance-bom-single-cost-20261026-v1/rollback.sh`。


## 2026-10-26 当前前端：BOM层级成本计算结果

已发布 `bom-cost-result-20261026-v1`。核算结果按BOM层级列出阶次、元件品号、属性、品名、规格、单位、组成用量、材料、人工、委外及合计；父级汇总自身及下级成本，按1单位主件折算，不能再次累加父子行。用户明确不需要制造费用、管理费用两列。

五个标签：成本计算结果、人工成本明细、委外加工成本明细、半成品成本明细、计算追溯明细。支持按属性及缺项筛选，行内展开自身费用和缺项，完整缺项清单及导出保留。

缺项不阻断已有金额展示。后端原本继续计算已知费用，前端现直接显示各类别KnownAmount及其合计，并标注“已知成本合计”；完整性标记和缺项明细继续保留。API Total为空仍表示完整总成本未确定，不将缺失单价或歧义报价猜成零。未知费用尚未计入；无需改变后端金额规则。

前端构建、原费用视图检查、12项层级/缺项/舍入检查及9项真实浏览器检查通过；本机实测有3项缺项时仍显示已知金额13.56元，材料父子汇总正确。云端只更新前端，后端和业务数据不变。前端SHA256：`74d0f8a0a4cf5262358dcf65e9892a54a02da23b04b78f8994c81a05593cc0f8`。备份：`/var/backups/finance-system/bom-cost-result-20261026-v1/frontend.tgz`；回滚：`bash /tmp/finance-bom-cost-result-20261026-v1/rollback.sh`。


## 2026-10-26 当前前端：材料单价归入维度表库

已发布 `material-dimension-20261026-v1`：移除材料进货单价独立侧栏菜单，整合到“明细查询 → 维度表库 → 材料进货单价”，保留追加、覆盖、查询与导出。BOM卡片直接定位该表；旧 `?m=material-prices` 书签自动定位维度表库。材料专用数据使用原接口，不加入通用整批导入表清单。

前端构建及10项Playwright检查通过，云端全部发布资源指纹匹配、服务和数据库健康。后端及业务数据未改。前端SHA256：`6ba833d2c167a380fef005e224b690733e45925c6dcd50ea016e21ebdde294ef`。备份：`/var/backups/finance-system/material-dimension-20261026-v1/frontend.tgz`；回滚：`bash /tmp/finance-material-dimension-20261026-v1/rollback.sh`。


## 2026-10-26 当前本地与云端版本：材料单价追加及独立管理

- 已发布 `material-price-library-20261026-v1`。材料单价从 BOM 页移至“数据导入导出 → 材料进货单价”；BOM 基础数据维护区新增同名跳转卡片，沿用现有导航和读写权限。
- 默认追加：新增材料和价格版本，重复记录跳过；新生效日自动结束上一条未设失效日的模板价格。同生效日内容冲突、明确失效日重叠均拒绝整批写入。覆盖为可选模式，替换文件内品号/单位的全部模板版本。
- 独立页面提供品号/品名搜索、当前有效价格/历史版本、按当前搜索条件导出完整结果；CSV 导出为相同七列模板，包含规格。当前价格筛选按生效日及失效日判断，过期和未来版本仅在历史模式显示。
- 本机及云端已重启同步。解析器和BOM检查通过；本机26项API、9项Playwright检查通过；云端26项API和全部发布资源指纹检查通过。验证只提交并清理合成记录，真实材料单价和进货记录指纹不变；真实CSV仅本机预检，未上传。
- 数据库迁移 `20261026_material_price_append.sql` 仅授予本机账号更新 `effective_to` 列的权限；云端同样为 `finance_runtime` 授予该列权限。
- 后端 SHA-256：`25490aa568ebd887c8a82d5c8bbac12e5768006348f9fc0b4ee5308afb2b9c3f`；前端 index SHA-256：`4222b8c4651cf64c12a86de2097e97f9f5803f6f6e994148e22c866661499070`。
- 发布记录：`D:/mgy/.deploy/finance-cloud/material-price-library-20261026-v1/deployment-manifest.txt`；云端完整备份：`/var/backups/finance-system/material-price-library-20261026-v1/`；回滚：`bash /tmp/finance-material-price-library-20261026-v1/rollback.sh`。


## 2026-10-26 当前本地与云端版本：材料单价模板

- 已发布 `material-unit-price-20261026-v1`：材料价格入口改用七列材料单价模板，支持 CSV/XLS/XLSX；按单价及有效期核价，不根据缺失的采购税额推断票种。CSV 支持 UTF-8/GB18030，重复行合并、单价保留六位，重叠有效期拒绝导入。
- 修复旧后端把“不支持 CSV”误报成“超过50MB”的问题。当前新后端分别提示文件为空、文件超限及格式不支持。
- 本机完成数据库迁移、备份及服务重启；云端完成新增表/视图迁移及 `finance_runtime` 授权，前后端均已更新。运行配置和密钥未随程序包覆盖。
- 本机真实 CSV 为214869字节，4105行去重后4096条，预检通过。本机和云端各17项接口检查通过，覆盖确认导入、重复导入、六位金额、GBK、预检回滚、列表、销售及SKU健康；所有合成数据已清理，原材料价格和进货记录指纹未变。未提交真实业务导入。
- 后端 SHA-256：`734aeea9e916141467e79de63f63d50922aee64345084e873be4db68b6f0adc9`；前端 index SHA-256：`24bef1b3ada6c285be54dd46f65ee9365614ecae1ee4b419f9fd4be96b60a7bd`。
- 发布记录：`D:/mgy/.deploy/finance-cloud/material-unit-price-20261026-v1/deployment-manifest.txt`。云端完整备份：`/var/backups/finance-system/material-unit-price-20261026-v1/`；代码回滚：`bash /tmp/finance-material-unit-price-20261026-v1/rollback.sh`，保留增量表及后续业务数据。
- 自动审批未允许上传真实CSV；已采用只上传代码、云端合成数据验证的替代方案。真实文件未上传云端。


## 2026-10-26 当前本地与云端版本：导入修复及结构同步

- 发布 `local-sync-20261026-v1`：品号覆盖导入保留历史无仓库库龄仍在引用的旧品号，单表和整批一致；上传文件中的主数据正常更新，预检显示保留数量。实现：`backend/ItemMasterImport.cs`。
- 云端缺少“品类”导致旧 5/新 6/旧 7 列成品 SKU 全部报表头不一致，现已补齐；同时同步 BOM 和材料采购取价结构，当前规范源码的前端、后端依赖及 Skill 均已发布。本地实例已重启。
- 数据库结构对比 753 字段无差异；公网单表/整批合成数据预检通过，未提交实际业务导入；只读冒烟 39 通过、51 跳过、0 失败。
- 后端 SHA-256：`1bfcacff4fd012300557382633066ae0ba5375316d5849b67318e98d1b4e75b1`；前端 SHA-256：`2354e7aa97a4da5439360ff22270f3a4e86bc332e5b97eac70c40621fba2098d`。
- 记录：`D:/mgy/.deploy/finance-cloud/local-sync-20261026-v1/deployment-manifest.txt`；服务器备份：`/var/backups/finance-system/local-sync-20261026-v1`；回滚：`bash /tmp/finance-local-sync-20261026-v1/rollback.sh`。云端角色为 `finance_runtime`，BOM 依赖系统 `postgresql-contrib` 的 `btree_gist` 扩展；详见云端部署说明新章节。

## 2026-10-20 当前云端版本：月度直接人工人数

- 本机和云端均已更新；生产成本人工分摊明细行显示机加组、包装组月度直接人工人数，薪资表按班组及“生产-直接人工”归集合计，多月份逐月显示。
- 部署 `production-headcount-20261020-v2`；后端 SHA-256：`be0334229ac5de827889623ce482d337ea0de7fd2d4a772bd0f978e824d43287`；前端 SHA-256：`b12d3514db2e3a251d44f49e59b883c84fe75da9cad7d5e93c06cbf334478fc0`。
- 发布记录：`D:/mgy/.deploy/finance-cloud/production-headcount-20261020-v2/deployment-manifest.txt`。变更前完整备份和回滚保存在 v1 目录；详见云端部署说明。

## 2026-10-07 当前云端版本：事实表整批导入

- 云端已部署 `fact-import-20261007-v1`：事实表库支持 ZIP／多 CSV 整批预检、覆盖或追加、确认导入；维度表和事实表文件按类型隔离。
- 后端 DLL SHA-256：`58609ccc495a53eac96296826681b513b6f83ab06ca1cfc5fe1936ad9707c31c`；前端 `index.html` SHA-256：`2fd0d9db17e19ce87ec8af270c61a7ed71260739af633b2fbc446ba071209eec`。
- 备份：`/var/backups/finance-system/fact-import-20261007-v1`；发布记录：`D:/mgy/.deploy/finance-cloud/fact-import-20261007-v1/deployment-manifest.txt`。

## 2026-10-07 当前云端版本：事实表整包导出与明细表分库

- 云端已部署 `fact-library-20261007-v2`：事实表一键导出 ZIP；明细查询按维度表库、事实表库分组并提供子入口。
- 后端 DLL SHA-256：`c862b15ba8e1de54765db509f6e59e0d5ced6ed66e71ec2b9db4f74c5d8268bf`；前端 `index.html` SHA-256：`f857702f7ba71559bdd36cf67d2caa4c84cbe555a3f6ebc5fc941efb62f1f02e`。
- 备份：`/var/backups/finance-system/fact-library-20261007-v2`；发布记录：`D:/mgy/.deploy/finance-cloud/fact-library-20261007-v2/deployment-manifest.txt`。

## 2026-09-29 材料核价导入换行修复

- 修复 Linux 上表头 CRLF、数据行 LF 混用导致 PostgreSQL COPY 报 unquoted newline found in data。统一记录换行为 CRLF，保留引号内的字段换行。
- Windows/Linux 解析器回归通过；Linux PostgreSQL 临时表精确复现旧错误、修复后 COPY 成功并回滚，未向正式业务表写入测试记录。当前源 XLS 的 148 行解析通过。
- 本地和云端后端 SHA-256：7d934d7eb698dd502e20dcc8ecb5bd196204520cfa5ddd762841c081be0bfcc3。
- 云端备份：/var/backups/finance-system/material-price-newline-20260929-v1；发布目录：D:/mgy/.deploy/finance-cloud/material-price-newline-20260929-v1。


## 2026-09-29 材料核价单（material-price-20260929-v1）

- 明细查询新增“材料核价单”快捷入口（dim_material_price），支持真实 XLS、XLSX、UTF-8/GB18030 CSV；提供空白 XLSX/CSV 模板。
- 保留采购核价模板的 35 列，重复表头按单头/明细区分；联合主键为单别＋单号＋序号，校验必填、日期、非负单价及重复行。正式导入沿用预检、确认、备份和事务回滚；自动纳入基础资料批量导入导出。
- 核价为原币参考价，保留含税与审核状态；不自动换算税/汇率、不改实际采购统计。此次仅新增空表，原工作簿 148 条记录仅用于隔离验证。
- 已更新 mfg-cost-data SKILL、维度/事实参考、数据字典和业务域地图。迁移文件：database/migrations/20260929_create_material_price.sql。
- 构建含 ExcelDataReader 3.8.0；部署必须同步 FinanceApi.dll、FinanceApi.deps.json 和 ExcelDataReader.dll。
- 后端 SHA-256：15a316a4bcc3ca0c23d3c2732643d9cecfd9c743ae8e2c628c26be696dd2c3ec；前端 index SHA-256：3d697dcb6e3548554f76c59ed759ff930f6320fccf1c7952f3673e5985cf83af。
- 备份目录：/var/backups/finance-system/material-price-20260929-v1；发布清单：D:/mgy/.deploy/finance-cloud/material-price-20260929-v1/deployment-manifest.txt。


## 2026-09-29 基础资料批量导入导出（最新）

- 明细查询新增整批入口，范围为全部 `dim_` 表：一个 ZIP 导出，每表一个 CSV；支持导入 ZIP 或多个 CSV。批量回导保留英文文件名和全部表头；原单表模板导入继续保留。
- 整批事务预检回滚后展示各表行数；确认后自动备份并一次提交，任一表失败整批回滚。覆盖带主键表时保留已被引用的键，禁止级联删除业务数据。
- 前端 index SHA-256：`b97bf5a89637e419e2d4d93cb62d17b5635717896733ecedcde320aec0e53695`；后端 DLL SHA-256：`99e4513109245c877a003fe0220e86f4bed24aedee0543e5e071b9ad7198ba51`。
- 隔离数据库真实处理器测试、UI 状态与布局检查、前后端构建通过。线上全部前端资源指纹、API/数据库健康、新接口未登录401检查通过。本地运行实例已同步。
- 发布记录：`D:/mgy/.deploy/finance-cloud/detail-batch-20260929-v1/deployment-manifest.txt`；云端备份：`/var/backups/finance-system/detail-batch-20260929-v1/`。

## 2026-09-29 采购当前明细导出（最新）

- 本地和云端已同步：在“跨月采购价格变化”的视图切换左侧增加“导出当前明细”。CSV 跟随当前视图、筛选、排序和金额单位，包含全部分页。
- 前端 index.html SHA-256：`51568b41bee289c8dd8c71c35582b4332895f84eb8b4223dba9fe4c8160755e9`。
- 后端未改动，现场 SHA-256：`aab7f7c7438530d2087c8576800eb9dbca542106c6cede9904a26f9619c4504d`。
- 专项导出测试、生产构建、线上全部发布文件指纹及 API/数据库健康检查通过。
- 发布记录：`D:/mgy/.deploy/finance-cloud/purchase-current-export-20260929-v1/deployment-manifest.txt`；备份：`/var/backups/finance-system/purchase-current-export-20260929-v1/frontend.tgz`。

## 2026-09-15 最新部署：原变动费用转入固定成本

- 已部署 `cvp-fixed-transfer-20260915-v1` 到 `49.234.53.40`，代码、前端、取值逻辑说明模块与运行时 Skill 同步。
- 变动成本仍仅取四项销售快照；固定成本改为费用结构中固定成本、固定费用、变动成本、变动费用四类合计。原变动费用池整体转入固定成本，不分摊到 SKU；不改费用维度原分类，不含损益类。
- 与最初“销售四项成本 + 变动费用池”的 CVP 模型相比，本次一减一加保持总成本及模型营业利润一致，保本指标按新固定成本重算。
- 2026-08 / 全部公司：变动成本 1,279,873.94 元；固定成本 966,230.27 元（原 775,163.81 元 + 转入 191,066.46 元）；边际贡献率 21.86045%；保本收入 4,419,992.62 元，保本销量约 10,870 件。
- 后端 DLL SHA-256：`faae498d5d6f7eed22f0ee7d5ca92604a189e5ae95111c07c4fa9e1f1acb639b`。
- 前端 index.html SHA-256：`5ec4c6298f3ca2c49c48aab43c681bc9305e826fe84e2dfef28fe3bc23611894`。
- 验证：前后端构建、Skill 校验通过；12 组原口径基线及发布后专项对账通过（含费用总额、固定成本、全部 SKU、保本指标、负边际贡献、空期间）；线上只读冒烟 39 通过、51 跳过、0 失败；公开页面资源与发布包一致。
- 记录：`D:/mgy/.deploy/finance-cloud/cvp-fixed-transfer-20260915-v1/deployment-manifest.txt`。
- 回滚：`bash /tmp/finance-cvp-fixed-transfer-20260915-v1/rollback.sh`；备份 `/var/backups/finance-system/cvp-fixed-transfer-20260915-v1/`。

## 2026-09-15 历史部署：本量利仅取销售四项成本

- 已部署 `cvp-four-costs-20260915-v2` 到 `49.234.53.40`，后端、前端及运行时 mfg-cost-data Skill 已同步。
- 变动成本仅取直接材料、委外加工、机加人工、包装人工四项销售快照；移除费用池叠加、SKU 公共费用分摊及 API `variableExpense` 字段。固定成本归集口径保持原规则。
- 页面统一称“变动成本”，卡片说明为“仅销售四项成本”；取值逻辑说明模块与 Skill 公式、SQL 示例同步更新。
- 2026-08 / 全部公司：变动成本 1,279,873.94 元，边际贡献率 21.86045%；旧版计入的额外费用 191,066.46 元已排除。
- 后端 DLL SHA-256：`b2de627676fbce8f78ab91ac73fcdc6150351277dc7b0c5a0864cfacb0926c84`。
- 前端 index.html SHA-256：`559884c5ed56ac16f7b186caa43b0dafa515619edde2010e32155577d8d472f2`。
- 验证：前后端构建、Skill 校验通过；线上 12 组月份/公司及全部 SKU 专项对账通过，覆盖负边际贡献和空期间；只读冒烟 39 通过、51 跳过、0 失败；公开 CVP/取值说明资源指纹一致。
- 记录：`D:/mgy/.deploy/finance-cloud/cvp-four-costs-20260915-v2/deployment-manifest.txt`。
- 回滚：`bash /tmp/finance-cvp-four-costs-20260915-v2/rollback.sh`；备份 `/var/backups/finance-system/cvp-four-costs-20260915-v2/`。

## 2026-09-12 历史部署：库龄明细导出

- 已部署 `aging-detail-export-20260912-v1` 到 `49.234.53.40`，仅更新前端。
- 库龄明细筛选条件左侧增加“导出明细”：按当前筛选导出全部记录，CSV 使用当前金额单位，缺失成本留空。
- 当前前端 index.html SHA-256：`01085c81c15bf7993d46f018071ab79e54527ee56f23c2a6b09d5bb17840bded`。
- 当前后端 DLL SHA-256：`271b43344e8ac3d21a2d97b1073cd76fea218d112117c3719eb31672d8b5eff3`。
- 验证：前端构建和 CSV 行为测试通过；线上静态资源指纹一致、API/数据库健康；只读冒烟 39 通过、51 跳过、0 失败。
- 记录：`D:/mgy/.deploy/finance-cloud/aging-detail-export-20260912-v1/deployment-manifest.txt`。
- 回滚：`bash /tmp/finance-aging-detail-export-20260912-v1/rollback.sh`；备份 `/var/backups/finance-system/aging-detail-export-20260912-v1/frontend.tgz`。


## 2026-09-12 历史部署：导入未匹配数据清单

- 已部署 `unmatched-import-20260912-v1` 到 `49.234.53.40`，以下为当前指纹，旧日期章节保留为历史记录。
- 后端 DLL SHA-256：`271b43344e8ac3d21a2d97b1073cd76fea218d112117c3719eb31672d8b5eff3`。
- 前端 index.html SHA-256：`8f34a6da907dea92853121db96b96538655d0970e566aaf1aafa5b898a34cf55`。
- 库龄、品号信息缺口支持全部记录导出；销售无生效价格、未匹配基准价格、库存标准成本映射五类缺口同步支持。原销售标准成本导出保留。
- 导出使用本次预检/导入响应的清单；更换文件、表、导入模式或重新校验时清除旧清单。错误提示旁提供 CSV 导出，非阻断缺口在预检/成功结果旁提供导出。
- 验证：前后端构建成功；只读冒烟 39 通过、51 跳过、0 失败；CSV 行数/转义/状态测试与隔离临时 SQL 表测试通过。线上服务、数据库健康且启动错误为 0。
- 部署记录：`D:/mgy/.deploy/finance-cloud/unmatched-import-20260912-v1/deployment-manifest.txt`。
- 回滚：`bash /tmp/finance-unmatched-import-20260912-v1/rollback.sh`；备份 `/var/backups/finance-system/unmatched-import-20260912-v1/`。


> 更新日期：2026-08-25
> 项目版本：v0.9.13
> 项目根目录：`D:\mgy\财务经营分析系统`  
> 用途：让新接手的 AI 在修改代码前，快速理解系统结构、业务数据、权限、安全边界、运行方式和高风险区域。

## 0. 新 AI 的正确阅读顺序

接手后先按顺序做这些事：

1. 运行 `git status --short`，确认用户尚未提交的修改；不要覆盖或回滚不属于本次任务的改动。
2. 阅读本文件，掌握系统结构和安全边界。
3. 涉及指标、报表、库存、成本或预算时，阅读 [`系统数据取值逻辑说明.md`](系统数据取值逻辑说明.md)。
4. 涉及 AI 回答时，阅读 `skills/mfg-cost-data/SKILL.md`；涉及 AI 研报设计时，阅读 `skills/slide-design/SKILL.md`。
5. 涉及数据库字段时，以当前实库 `information_schema`、视图定义和后端查询为准，不凭字段名猜含义。
6. 涉及写入、导入、重算、备份或恢复演练时，先确认事务、备份、权限和数据范围。
7. 修改后至少执行后端构建、前端构建和默认只读测试；有副作用的集成测试只能在隔离测试库显式执行。

### 0.1 2026-08-23 当前接手快照

这是下一次继续开发时必须先看的状态，不要只依据 Git HEAD 判断腾讯云实际版本。

- **云端部署的目录结构、构建/部署/回滚流程、指纹校验，见专档 [`云端部署说明.md`](云端部署说明.md)**（要部署云服务器时先读它，不要每次重新探索）。
- 腾讯云地址：`49.234.53.40`；应用目录：`/opt/finance-system`。
- SSH 密钥（Windows）：`D:\mgy\.deploy\finance-cloud\id_ed25519`；`scp`/`ssh` 必须带 `-i` 该密钥，否则命令会挂起等密码。
- 当前线上后端 DLL SHA-256：`faae498d5d6f7eed22f0ee7d5ca92604a189e5ae95111c07c4fa9e1f1acb639b`（cvp-fixed-transfer-20260915-v1）。
- 当前线上前端 `index.html` SHA-256：`5ec4c6298f3ca2c49c48aab43c681bc9305e826fe84e2dfef28fe3bc23611894`（固定成本含原变动费用池）。
- 当前线上 nginx 主配置 SHA-256：`cba7024048ce30d45c9f91cc5dd3c9730cd9e60d0b2cdbd6d48977662113ae00`；HTTPS 响应已启用同源脚本/连接约束的 CSP。
- 当前线上 `mfg-cost-data/SKILL.md` SHA-256：`b6450e24b76502a7ec8a50ef602d6f0688da9545add740146011ed028b967112`；`reference/facts.md`：`28eba055575f23d49bfb8973fd68ab74fb6ec73494f8f4dc46005c373b37dc2b`（原变动费用转入固定成本）。
- 当前线上 `slide-design/SKILL.md` SHA-256：`6bbb771d421e43521ee9cf0ef2dca682b685387fb78f1f8da11ffc9acc835486`（2026-08-18 热更新：铁律 4 对比度、图表标签色、禁止 absolute；**不编译、不重启**）。本地工作区应与之一致。
- 最新部署记录：[`monitoring-long-task-20260825-v1/deployment-manifest.txt`](../.deploy/finance-cloud/monitoring-long-task-20260825-v1/deployment-manifest.txt)（上一成功版 [`dim-product-five-column-csv-20260825-v2`](../.deploy/finance-cloud/dim-product-five-column-csv-20260825-v2/deployment-manifest.txt)）。
- 云端备份：`/var/backups/finance-system/monitoring-long-task-20260825-v1/`。
- 云端快速回滚：后端 `/opt/finance-system/backend.pre-monitoring-long-task-20260825-v1`、前端 `/opt/finance-system/frontend.pre-monitoring-long-task-20260825-v1`；回滚脚本在 `/tmp/finance-monitoring-long-task-20260825-v1/rollback.sh`。
- 半成品标准口径线上全期间复核：产值 `7,616,076.871509`、标准直接材料 `4,827,057.661856`、标准机加人工 `1,183,255.107344`；生产入库量 `364,198`，已匹配 `362,005`、未匹配或成本歧义 `2,193`，匹配率 `99.397855%`；三项接口汇总、月度趋势和独立 SQL 一致。实际薪资机加人工 `1,476,673.754987` 仅保留在人工分摊模块。
- 成品标准口径线上全期间复核：标准直接材料 `6,461,718.235603`、标准委外加工 `1,939,462.770370`、标准人工（机加+包装）`1,432,061.555068`；生产入库量 `48,704`，已匹配 `48,152`、未匹配/无效/成本歧义 `552`，匹配率 `98.866623%`；三项接口汇总、月度趋势和独立 SQL 一致。实际包装人工 `573,044.443083` 仅保留在人工分摊模块。
- 线上已创建 `dim_item_master` 并授予 `financeapp` 最小所需表权限；部署后为 0 行，业务品号数据仍需从“明细查询 → 品号信息”覆盖导入。
- 线上已支持 WPS/Excel 保存 CSV 时产生的末尾空白列：只有空表头且被丢弃列的所有单元格都为空时才自动清理；存在实际内容仍拒绝导入。
- 成品 SKU 5 列 CSV 线上验证：用户实际 GB18030/WPS 文件在 `confirm=false + replace` 下预检成功，完整恢复 `5,552` 行，不再提示“价格尾列”；预检前后正式表均为 `5,552` 行。
- `dim_standard_hours` 线上预检确认：末尾空白第 5 列会自动归一为 4 列，`csvNormalized=true`；预检事务回滚后表行数未变化。
- 本次部署后验证：品号信息为 0 行时，无仓库库龄预检和直接确认均返回 `409 / ITEM_MASTER_REQUIRED`；品号信息不完整时返回 400 并列出缺失品号；旧版带仓库库龄预检返回 200；正式库龄仍为 9,824 行；公网健康检查正常，启动错误为 0。
- 登录保护验证：账号连续第 5 次失败后返回 `429 / ACCOUNT_TEMPORARILY_LOCKED`，锁定期间正确密码仍拒绝，锁定到期后正确登录并清零；同一真实客户端 IP 第 11 次尝试返回 `429 / LOGIN_RATE_LIMITED`。临时测试账号和失败记录已清除。
- XSS/CSP 验证：恶意供应商名 `<img ... onerror=...>` 的标签字符会转义为纯文本；公网首页和采购分析 JS 返回 200，CSP 响应头存在，API/nginx 均正常。
- 研报截图修复验证：生成页可自动截取当前 16:9 页面，也可粘贴/上传 PNG、JPEG、WebP（最大 8 MB）并调用设计角色 B；线上 `kimi-k2.6` 合成图片实测返回 `vision=true`、`complete=true`、`pages=1`，保留测试数字和 `data-source-ids`，只替换选中页。临时账号、会话和 AI 安全/用量记录已随账号级联清除。
- 指令式页面修改验证：入口改为“截图问 AI 改本页”，不再预填自动修复内容；前后端均拒绝空指令。线上带最近修改上下文的明确指令实测返回 `vision=true`、`complete=true`、`pages=1`，保留数字和来源编号；临时账号残留为 0。
- 半成品成本合计拦截验证：`合计`必须等于材料、人工、委外、制造费用、管理费用五项之和，元件品号/合计不可为空；线上用合计 14、五项合计 15 的虚构覆盖预检返回 400 和差额 -1，正式表预检前后均为 4,912 行，事务完整回滚，临时账号残留为 0。
- 取值逻辑说明验证：系统设置菜单已包含新入口，页面由统一 Markdown 口径文档编译生成 20 个模块、23 个章节；桌面端目录切换与全文搜索正常，390px 手机宽度切换为章节下拉且无页面横向溢出；公网入口和说明模块分包均通过指纹与关键文本校验。

v0.9.1 关于 SKU/价格匹配的处理方式已定稿并纠偏：

- 关联键的首尾空格统一在**导入时** `btrim` 规范化入库（`ValidateImportedTableAsync` 对 `dim_product`、`fact_sales`、`dim_product_price`、`fact_standard_cost` 执行），查询侧恢复**索引友好的等值匹配**。
- 绝不再把关联列包进 `upper(btrim(...))`：2026-08-17 在腾讯云生产库实测 `EXPLAIN (ANALYZE, BUFFERS)`——等值匹配走索引约 `33ms`，而 `upper(btrim())` 退化成 Seq Scan，价格匹配 `35s`、标准成本匹配 `4.2s`，与 08-15 的 20–83 秒事故同源。此改动已从工作区移除。
- 前端已使用工作区便携 Node/Vite 完成生产构建并随 2026-08-23 版本部署。
- 部署纪律不变：从已知线上基线隔离构建、部署脚本内置当前 DLL/前端/Skill 指纹校验、自动备份和失败自动回滚。

## 1. 系统一句话说明

这是一个汽车外饰件代工厂的财务经营分析系统，覆盖销售盈利、现金流、库存、本量利、SKU 盈利、生产成本、委外付款、预算、AI 分析、数据治理和系统运维。

系统不是通用 SaaS。它的核心业务逻辑围绕：

`销售 → 机加生产 → 委外加工 → 成品入库 → 库存 → 成本与费用 → 现金流 → 管理利润`

工厂背景：

- 两个厂区：丹阳、三井；
- 三个事业部：机加生产部、工装组、时氪；
- 产品按 SKU/SKU2 管理；
- 代工业务定价权弱，分析重点是成本、效率、标准差异和费用控制；
- 主要数据年份为 2026 年，部分销售含 2025 年末。

## 2. 技术架构

```mermaid
flowchart LR
    U["浏览器 / Vue 3"] -->|"HTTP 5173；/api 代理"| B["ASP.NET Core API<br/>5080"]
    B -->|"Npgsql / Dapper"| P["PostgreSQL<br/>5433"]
    B -->|"OpenAI 兼容或 Anthropic"| X["AI HTTPS 转发<br/>8788"]
    B --> S["项目内 AI Skills"]
    B --> F["导入快照 / 日志 / 数据库备份"]
```

| 层 | 技术 | 当前约定 |
|---|---|---|
| 前端 | Vue 3、Vite 6、ECharts、Axios | `frontend/`，开发端口 5173 |
| 后端 | ASP.NET Core、.NET 10、Dapper、Npgsql | `backend/`，固定监听 `http://localhost:5080` |
| 数据库 | PostgreSQL | 本机端口 5433 |
| AI | Microsoft.Extensions.AI、Semantic Kernel、OpenAI SDK、Anthropic SDK | 模型配置保存在 `llm_config` |
| AI 转发 | Node.js 自建 HTTPS 转发脚本 | `tools/ai_https_proxy.mjs`，端口 8788 |
| 图表 | ECharts + 部分 HTML/CSS/SVG 研报 | 经营页面用 ECharts，AI 研报设计输出 HTML |

当前实库已核对为：

- 48 张普通表；
- 2 个核心视图：`vw_sales_profit_base`、`vw_outsourcing_payment_base`。

不要用文档中的固定表数量判断数据库是否完整；应以当前 schema 和迁移记录为准。

## 3. 启动方式和运行依赖

### 3.1 推荐启动

双击：

```text
启动.bat
```

实际调用：

```powershell
tools\start_finance_system.ps1
```

启动器依次检查或启动：

1. PostgreSQL：`127.0.0.1:5433`
2. AI HTTPS 转发：`127.0.0.1:8788`
3. 后端：`127.0.0.1:5080`
4. 前端：`127.0.0.1:5173`

启动器有互斥锁，重复双击不会重复启动。后端运行中不会重新编译，因为 Windows 会锁住 DLL。

### 3.2 分别启动

```powershell
cd backend
dotnet run
```

```powershell
cd frontend
npm install
npm run dev
```

本机还提供工作区运行时：

- .NET：`D:\mgy\.dotnet\dotnet.exe`
- PostgreSQL 工具：`D:\pg\pgsql\bin`
- Node.js：启动脚本优先搜索用户或工作区 `.workbuddy\binaries\node\versions`

### 3.3 健康检查

| 服务 | 检查地址 |
|---|---|
| 后端进程 | `http://127.0.0.1:5080/` |
| 后端 + 数据库 | `http://127.0.0.1:5080/api/health` |
| 前端 | `http://127.0.0.1:5173/` |
| AI 转发 | `http://127.0.0.1:8788/health` |

### 3.4 日志位置

一键启动日志在工作区外层：

```text
D:\mgy\logs\finance-system\
```

主要文件：

- `finance-api.out.log`
- `finance-api.err.log`
- `vite.out.log`
- `vite.err.log`
- `ai-https-proxy.out.log`
- `ai-https-proxy.err.log`

后端请求监控的按日日志在：

```text
backend\logs\finance-api-YYYY-MM-DD.jsonl
```

数据库自身日志在：

```text
D:\mgy\pgdata\logfile.log
```

## 4. 配置与密钥

主要配置文件：

```text
backend\appsettings.json
```

重要配置组：

- `ConnectionStrings:Pg`
- `Database:RunStartupMigrations`
- `Database:ProtectedPasswordFile`
- `Skill:Path`
- `Design:SkillFile`
- `Monitoring:*`
- `Security:AllowedOrigins`
- `Security:SessionHours`
- `Security:PasswordPolicy:*`
- `Security:Cookies:Secure`
- `Security:DataScopes:*`
- `Security:AiRateLimit:*`
- `Security:AiDailyBudget:*`
- `Backup:*`

注意：

- 不要把数据库密码、模型 API Key、审计 HMAC、会话 Token 或数据保护密钥写入文档、日志、测试输出和提交记录。
- `appsettings.json` 可被环境变量覆盖；部署环境的真实值不一定等于文件值。
- 本机数据库使用 `financeapp` 最小权限账号；连接密码不写入 `appsettings.json`，而是由 Windows DPAPI 机器级保护后保存在 `C:\ProgramData\FinanceApi\database-password.dpapi`，文件 ACL 仅允许系统和管理员读取。
- `Security:AiDailyBudget:Mode=disabled` 表示内部系统不按日额度停用 AI；`Security:AiRateLimit:*` 的分钟级防刷仍然生效。若将来要启用费用硬上限，必须显式改为 `Mode=enforced`。
- 模型 API Key 存入 `llm_config` 前由 ASP.NET Data Protection 加密；Windows 上密钥环使用 DPAPI 保护。
- 代码默认密钥目录是 `backend/security-keys`，但现有部署说明称生产密钥环已移到 `C:\ProgramData\FinanceApi\security-keys`。接手时要核对环境变量/部署配置，不要擅自迁移或删除密钥环，否则已加密模型 Key 可能无法解密。
- 本机 HTTP 开发时 `Security:Cookies:Secure=false`；部署 HTTPS 时必须改为 `true`，并同步配置 HTTPS AllowedOrigins。
- 管理员可通过 `/api/security/readiness` 检查明文模型 Key、默认密码、Secure Cookie、AllowedOrigins、审计 HMAC 和密钥环就绪状态。

## 5. 目录和代码职责

| 路径 | 作用 | 接手提示 |
|---|---|---|
| `backend/Program.cs` | 主入口、启动迁移、绝大多数分析接口、导入、认证、模型、AI | 约 8,000 行，当前仍是单体文件；修改要缩小范围 |
| `backend/AppState.cs` | 连接串、Skill、利润表配置、LLM 兜底、只读 SQL 检查 | AI/预算共享状态 |
| `backend/SecurityGuard.cs` | 服务端会话、模块权限、CSRF、密码哈希、AI 限流 | 新接口必须考虑这里 |
| `backend/DataScopeGuard.cs` | 全部/汇总/公司/场地数据范围 | 新接口必须明确能否可靠切片 |
| `backend/AiScopedDataTools.cs` | AI SQL 临时视图、降权角色、超时、结果截断 | 不得放宽成任意 SQL |
| `backend/AiAbuseGuard.cs` | AI 日额度、风险评分、HMAC 审计、并发槽位 | 客户端断连时须立即释放占用槽位；不得记录原始敏感 Prompt |
| `backend/DesignDeckCompleteness.cs` | 研报分批、完整性/对比度/布局校验、对比度修复、批提示词 | 改设计规则时同步 Skill 与 `BuildBatchPrompt` |
| `backend/UltraEconomyDeckRenderer.cs` | 极省/节省模式固定模板 fallback | 与 `DesignDeckCompleteness` 共用分批单元 |
| `backend/AiInsights.cs` | 自动异常 Top10 | 部分口径尚未完全复用页面统一视图 |
| `backend/BudgetEndpoints*.cs` | 新预算引擎、聚合、工作流、种子模板 | 有启动时清理内置预算的高风险行为 |
| `backend/DataQualityEndpoints.cs` | 数据质量规则和评分 | 管理员接口，全库扫描 |
| `backend/SystemMonitoring.cs` | 请求、异常、慢请求、慢 SQL、数据库状态 | 进程内最多保留配置数量 |
| `backend/DatabaseBackup.cs` | 一致性备份、保留策略、恢复演练 | 调用外部 `pg_dump/pg_restore` |
| `backend/ModelKeyProtector.cs` | 模型 Key 静态加密 | 依赖持久化密钥环 |
| `frontend/src/App.vue` | 登录后壳、菜单、权限、全局期间/公司/仓库筛选 | 没有 Vue Router |
| `frontend/src/api.js` | 所有 API 封装、CSRF、SSE、格式化 | 新接口通常要在这里接入；SSE 须支持 AbortSignal |
| `frontend/src/slideHtml.js` | 研报 HTML 清洗、拆页、对比度修复、布局稳定 | 预览/报告中心/SlideDeck 必须共用，勿分叉 |
| `frontend/src/views/SlideDeck.vue` | AI 研报全屏演示、翻页、停止设计 | 由 `Ai.vue` 打开；遮罩点击不关闭 |
| `frontend/src/views/Ai.vue` | AI 分析页、设计研报入口、AbortController | `openDeck` 可重开已生成 deck；`stopDesign` 中断 SSE |
| `frontend/src/views/` | 各页面 | 当前经营概览是 `OverviewMetrics.vue` |
| `frontend/src/components/PandaAssistant.vue` | 全局熊猫 AI 助手 | 与 AI 历史会话联动 |
| `database/migrations/` | SQL 迁移记录/部署脚本 | 没有自动迁移框架逐文件执行 |
| `skills/mfg-cost-data/` | AI 业务分析 Skill、字段字典、预算 P&L 配置 | 每次 AI 请求重新读取 |
| `skills/slide-design/` | AI 研报设计 Skill | 设计模型只消费分析结果 |
| `templates/` | 导入模板 | 修改导入字段时同步更新 |
| `tests/` | 构建和冒烟/集成测试 | 默认模式只读；集成模式有副作用 |
| `tools/` | 启动器、AI 转发、CSV/模板辅助脚本 | 启动环境依赖这里 |

当前未接入或旧路径：

- `frontend/src/views/Overview.vue`、`OverviewClean.vue` 不是当前概览页；
- 当前概览是 `OverviewMetrics.vue`；
- `frontend/src/views/Budget.vue` 是旧预算页面，当前菜单使用 `BudgetCompose.vue`、`BudgetFill.vue`、`BudgetApprove.vue`；
- `/api/inventory` 是旧库存接口，当前页面使用 `/api/inventory2`；
- `/api/budget` 是旧预算接口，当前页面主要使用 `/api/budget/*` 新引擎；
- `backend/BudgetFillPlugin.cs` 当前没有发现运行时引用，不要误以为它驱动现有预算页面；
- `SlideDeck.vue` 仍被 `Ai.vue` 使用，不是废弃文件。

## 6. 信息可信优先级

不同信息要按不同来源判断：

| 要确认的内容 | 首选来源 |
|---|---|
| 实际数据库有哪些表/列/约束 | 当前实库 `information_schema`、`pg_catalog` |
| 页面实际怎样计算 | 当前后端查询、视图定义、前端二次计算 |
| 销售/库存/预算等完整口径 | `系统数据取值逻辑说明.md`，再回查代码 |
| AI 当前会被怎样提示 | `skills/mfg-cost-data/SKILL.md` |
| AI 字段字典 | `skills/mfg-cost-data/reference/*.md` |
| 预算管理利润表配置 | `skills/mfg-cost-data/pnl.json` |
| 研报设计约束 | `skills/slide-design/SKILL.md`（视觉 token 见 `references/sap-fico-visual-system.md`） |
| 历史改动 | `CHANGELOG.md`、`database/migrations/*.sql` |
| 当前部署和启动 | `tools/start_finance_system.ps1`、`appsettings.json` |

不要把 `README.md` 或 Skill 当成永远正确的数据库事实。当前已知文档漂移：

1. README 表数量比实库少 1 张；
2. AI Skill 的表数量说明滞后；
3. AI Skill 某些旧段落仍写 `fact_sales."销售价格"` 为唯一销售收入，而页面已使用统一盈利视图的有效收入；
4. AI Skill 某些旧段落仍提到从 `dim_product` 取未税价，但当前未税价已迁到 `dim_product_price`。

如果修改了业务口径，需要同时更新代码、`系统数据取值逻辑说明.md`、AI Skill/字段字典和测试，不能只改其中一处。

## 7. 数据库概览

### 7.1 命名与类型

- 表名为英文小写，如 `fact_sales`；
- 业务列名大多为中文，SQL 中必须使用双引号，如 `"销售价格"`；
- 很多日期/月份列是文本而不是 `date`；
- 期间过滤要兼容 `YYYYMM`、`YYYY-M`、`YYYY-M-D`、`YYYY-MM-DD`；
- `Program.cs` 中的 `NormPeriod`、`YmExpr`、`Where` 是主要通用期间函数；
- 不要直接对文本日期使用 `EXTRACT` 或 `date_trunc`。

### 7.2 关键事实表

| 表 | 主要用途 |
|---|---|
| `fact_sales` | 销售业务字段、收入快照、四项成本快照 |
| `fact_expense` | 制造费用和期间费用 |
| `fact_cash_flow` | 收付款流水 |
| `fact_standard_cost` | 按 SKU2 和生效期版本化的成品标准成本 |
| `fact_finished_goods_receipt` | 成品生产入库及实际成本 |
| `fact_semi_finished_receipt` | 半成品生产入库及成本 |
| `fact_semi_finished_cost` | 按元件品号和生效期版本化的半成品/BOM 单位成本 |
| `fact_outsourcing_receipt` | 委外验收、退货、报废、原单金额 |
| `fact_purchase_detail` | 采购验收/退货、供应商、品号、数量、未税/含税金额、开票及交货仓库 |
| `fact_payroll` | 薪资和出勤工时 |
| `fact_labor_allocation` | 月度人工工时去向 |
| `fact_raw_material_inventory` | 原材料进销存快照 |
| `fact_semi_finished_inventory` | 半成品进销存快照 |
| `fact_finished_goods_inventory` | 成品进销存快照 |
| `fact_inventory_aging` | 分库龄数量和金额；新版为无仓库的日期×品号汇总快照 |

### 7.3 关键维度表

| 表 | 主要用途 |
|---|---|
| `dim_company` | 事业部 |
| `dim_product` | SKU/SKU2/品号/中文名/类别，不再作为权威价格表 |
| `dim_product_price` | 按 SKU、公司、生效期维护未税价 |
| `dim_expense_structure` | 费用固定/变动及损益分类 |
| `dim_standard_hours` | 半成品各工序单位标准工时 |
| `dim_labor_activity` | 工时去向、效率分母和成本归属 |
| `dim_outsourcing_price` | 委外供应商、工艺、品名、生效期和计价方式 |
| `dim_outsourcing_weight` | 委外子件单重 |
| `dim_item_master` | ERP 品号信息；以品号类别编码派生库龄存货分类，主要仓库不参与分类 |
| `dim_inventory_cost_mapping` | 库存品号到成品/半成品成本编码的版本化映射 |
| `dim_warehouse` | 厂区/仓库 |

### 7.4 应用与治理表

主要包括：

- 用户和会话：`app_user`、`app_session`
- 模型配置：`llm_config`
- AI：`ai_conversation`、`ai_message`、`ai_report`、`ai_usage_daily`、`ai_security_event`
- 数据范围审计：`data_scope_security_event`
- 导入与重算日志：`app_data_import_log`、`app_sales_cost_recalculation_log`
- 经营目标：`app_metric_target`
- 新预算引擎：`budget_template`、`budget_entry`、`budget_batch`、`budget_assignment`
- 旧预算：`app_budget`
- 预算 AI 会话预留表：`budget_fill_*`、`budget_design_*`

### 7.5 两个核心视图

#### `vw_sales_profit_base`

经营概览、本量利、SKU 盈利共同读取。

必须记住：

- 收入优先级：销售收入快照 → 成交单价×数量 → 销售日期有效价格×数量 → 空；
- 价格优先精确 SKU，公司专属价优先通用价；SKU2 只在候选价一致时回退；
- 利润成本使用销售发生时保存的四项成本快照；
- 当前标准成本只用于匹配状态、导入和受控重算，不在查询时静默覆盖历史快照。

#### `vw_outsourcing_payment_base`

委外付款页面共同底表。

必须记住：

- 价格按供应商 + 工艺 + 品名层级 + 生效期匹配；
- 品名专用价优先通用价；
- 支持按件和按重量；
- 价格表未匹配时回退单据委外单价；
- 退货反向冲减；
- 报废扣款取半成品单位成本。

## 8. 20 个菜单模块

| 模块 | 前端文件 | 主要接口 | 权限码 | 核心数据 |
|---|---|---|---|---|
| 经营概览 | `OverviewMetrics.vue` | `/api/overview` | `overview` | 销售统一底表 + 费用 |
| 现金流量 | `CashFlow.vue` | `/api/cashflow` | `overview` | 现金流事实表 |
| 库存分析 | `Inventory.vue` | `/api/inventory2` | `inv` | 三张进销存 + 库龄 + 成本映射 |
| 本量利分析 | `Cvp.vue` | `/api/cvp` | `cvp` | 销售统一底表 + 费用结构 |
| SKU 盈利 | `SkuProfitability.vue` | `/api/sku-profitability` | `overview` | 销售统一底表 + 费用分摊 + 标准成本 |
| 生产成本 | `Production.vue` | `/api/production` | `prod` | 入库、价格历史、薪资、工时、标准工时 |
| 委外付款 | `OutsourcingPayment.vue` | `/api/outsourcing-payment` | `outsourcing` | 委外统一底表 |
| 采购分析 | `PurchaseAnalysis.vue` | `/api/purchase-analysis` | `outsourcing` | 采购明细事实表 |
| AI 分析 | `Ai.vue` | `/api/ai/*` | `ai` | Skills + 受限 SQL + 自动洞察 |
| 报告中心 | `ReportCenter.vue` | `/api/reports` | `ai` | 当前用户的 `ai_report` |
| 明细查询 | `DetailQuery.vue` | `/api/detail/*` | `detailview`；写入另需 `dataio` | 原始 fact/dim 表 |
| 预算编制 | `BudgetCompose.vue` | `/api/budget/templates` 等 | `budget` | 模板、维度、任务分发 |
| 预算填报 | `BudgetFill.vue` | `/api/budget/grid` 等 | `budget` | 月度预算单元格 |
| 预算审批 | `BudgetApprove.vue` | `/api/budget/approval` 等 | `budget` | 批次、上年实际、预算 P&L |
| 账号设置 | `Accounts.vue` | `/api/users` | `acct` + 管理员角色 | 用户、权限、范围 |
| 数据质量 | `DataQuality.vue` | `/api/data-quality` | `acct` + 管理员角色 | 全库规则扫描 |
| 运行监控 | `Monitoring.vue` | `/api/monitoring` | `acct` + 管理员角色 | 请求、慢 SQL、PG 状态 |
| 数据库备份 | `DatabaseBackup.vue` | `/api/database-backups` | `acct` + 管理员角色 | 备份元数据、外部 PG 工具 |
| 模型配置 | `LlmConfig.vue` | `/api/llm` | `llm` + 管理员角色 | 加密模型配置 |

完整字段公式和回退条件见 `系统数据取值逻辑说明.md`。

## 9. 前端必须知道的结构

### 9.1 没有 Vue Router

`App.vue` 直接维护当前模块：

- 初始模块从 `?m=模块键` 读取；
- 页面组件用 `defineAsyncComponent` 懒加载；
- 当前组件通过 `<component :is="...">` 切换；
- 部分 AI 明细跳转会更新 URL；
- 普通菜单切换主要改变内存状态，不是完整路由。

因此新增页面不能只新增 `.vue` 文件，还要修改：

1. `App.vue` 组件导入；
2. `groups` 菜单；
3. 页面权限码；
4. 数据范围的 `scopeAllows`；
5. 必要的全局 period/company/warehouse props；
6. `api.js`；
7. 后端 `SecurityGuard.RequiredModule`；
8. 后端 `DataScopeGuard`；
9. 测试。

### 9.2 全局筛选

`App.vue` 管理：

- 多年份；
- 多月份；
- 公司；
- 仓库；
- 金额单位（元/万）；
- AI 明细跳转参数。

期间会拼成：

```text
YYYY-MM,YYYY-MM,...
```

取消全部月份得到 `none`，不是 `all`。

库存是特殊单月快照模块：

- 只能选择一个有效库存月份；
- 月份来自 `/api/inventory/periods`；
- 请求使用 AbortController 和请求序号，防止旧请求覆盖新结果。

现金流和 SKU 盈利在菜单切换时默认设为全部期间。

### 9.3 前端权限不是安全边界

`App.vue` 会隐藏无权限菜单，但真正的安全边界是后端：

- `SecurityGuard`
- `DataScopeGuard`
- 各管理员接口自身的角色检查

增加权限或数据范围时，前后端必须同时改；不能只隐藏菜单。

### 9.4 API 和会话

- Axios `baseURL='/api'`；
- Cookie 会话，`withCredentials=true`；
- 会话 Token 只在 HttpOnly Cookie；
- JavaScript 只能读取 CSRF Cookie，并在写请求带 `X-CSRF-Token`；
- 401 会清除本地用户展示信息并触发重新登录；
- SSE 使用原生 `fetch`，也必须携带 CSRF 和 Cookie。

## 10. 后端启动和迁移模型

### 10.1 启动时会做什么

`Program.cs` 启动时会：

1. 注册 CORS、Data Protection、监控、备份后台任务、AI 限流；
2. 验证 AI 专用数据库角色；
3. 启用会话认证、数据范围、AI 风险、限流和请求监控中间件；
4. 直接执行大量 `CREATE TABLE`、`ALTER TABLE`、索引和视图 DDL；
5. 加密迁移旧模型 Key；
6. 把旧明文密码升级为 PBKDF2 哈希；
7. 重建两个核心视图；
8. 加载 AppState、AI Skill 路径和 `pnl.json`；
9. 调用预算内置模板种子；
10. 挂载业务接口并启动服务。

### 10.2 没有自动迁移框架

`database/migrations/*.sql` 是迁移记录和部署脚本，但运行时没有 EF Migration/Flyway/Liquibase 逐文件执行机制。生产运行账号 `financeapp` 没有 DDL、对象所有权、建库或建角色权限，`Database:RunStartupMigrations` 默认必须保持 `false`。

这意味着新增数据库结构时通常要同时考虑：

- 使用独立迁移管理员在停机窗口执行 SQL，完成后再启动应用；
- 云端是否需要独立 SQL 迁移；
- 应用账号是否拥有 DDL 权限；
- `financeapp` 的 DML/角色授权；
- AI 只读角色是否仍被正确限制；
- 备份恢复角色是否需要调整；
- 测试和数据字典是否同步。

`Program.cs` 中仍保留历史兼容 DDL，但默认不会由运行账号执行。启动时 `DatabasePrivilegeGuard` 会检查当前账号；若账号是超级管理员、数据库/业务对象所有者、可建库/建角色/创建架构对象或可切换到危险角色，系统会直接拒绝启动。升级后仍需检查迁移执行结果、`finance-api.err.log` 和实际 schema。

## 11. 权限、安全和数据范围

### 11.1 认证

- 服务端会话表：`app_session`
- Cookie：`finance_session`（HttpOnly）、`finance_csrf`（供前端回送）
- SameSite：Strict
- 非 GET/HEAD/OPTIONS 的 `/api` 请求必须通过 CSRF
- 密码：PBKDF2-SHA256，210,000 次迭代
- 修改密码或管理员重置密码会撤销用户全部会话
- `财务总监` 角色额外映射为后端 `admin`

公开接口只有：

- `/api/health`
- `/api/auth/login`
- 非 `/api` 的服务根路径

其他 `/api` 默认需要登录。

### 11.2 模块权限码

| 权限码 | 控制范围 |
|---|---|
| `overview` | 经营概览、现金流、SKU 盈利 |
| `inv` | 库存 |
| `cvp` | 本量利 |
| `prod` | 生产成本 |
| `outsourcing` | 委外付款、采购分析 |
| `ai` | AI 分析、AI 报告 |
| `detailview` | 明细查看和导出、成本预检 |
| `dataio` | 明细导入、销售成本正式重算；系统自动补 `detailview` |
| `budget` | 新预算引擎 |
| `acct` | 账号/治理菜单；部分接口还要求 admin |
| `llm` | 模型菜单；实际管理还要求 admin |
| `ALL` | 全部模块 |

导入和正式销售成本重算还要求角色为管理员或“成本会计”。模块中间件先于接口角色判断执行，因此“成本会计”角色本身不等于拥有 `dataio`；部署预检要使用管理员/财务总监，或明确同时具备 `dataio` 的成本会计账号。

### 11.3 数据范围

| 范围 | 后端行为 |
|---|---|
| 全部厂区/全部事业部 | 不额外限制 |
| 仅查看汇总 | 禁止明细、现金流、SKU、销售成本、采购分析和 AI；前端只显示概览 |
| 指定公司 | 强制概览、现金流、CVP、SKU、销售成本使用该公司；拒绝无法验证公司维度的库存、生产、委外、采购和明细 |
| 指定厂区 | 允许 AI、委外付款和采购分析；委外按仓库名称、采购按交货仓库前缀；其他无法可靠按厂区隔离的接口拒绝 |
| 未知范围 | 安全拒绝，并写审计记录 |

重点：

- 数据范围中间件是安全拒绝模型；
- 生产入库等数据没有可靠公司/厂区字段，不能靠猜测开放；
- 公司范围 AI 和场地范围 AI 只生成可可靠切片的数据，不应返回全局自动洞察；
- 所有数据范围拒绝写入 `data_scope_security_event`。

### 11.4 AI 安全

- AI 接口使用 Token Bucket 限流；
- 另有日请求数、输入/输出字符预算；
- 风险审计只保存 HMAC/哈希和信号，不应保存原始敏感 Prompt；
- AI SQL 必须是单条只读 `SELECT/WITH`；
- 禁止 DDL/DML、危险函数、分号和管理函数；
- SQL 事务中切换到 `finance_ai_reader`；
- 只授权当前用户范围的临时视图；
- SQL 超时 8 秒；
- 最多返回 300 行；
- 结果文本超过约 9,000 字符截断。

## 12. AI 子系统

### 12.1 两个模型角色

- 分析模型 A：查询/分析数据，输出结论；
- 设计模型 B：把 A 的分析结果排成 HTML 研报/幻灯片。

角色模型优先，未配置时回退默认模型。

当前代码的重要细节：`PickModel` 只检查角色标记/默认标记和 API Key，不检查 `enabled` 字段。因此即使页面把模型设为禁用，只要它仍被标记为 analyst/designer/default 且有 Key，运行时仍可能选中。这是现有实现，不要按 UI 文案假设“禁用一定不参与”。

支持：

- OpenAI 兼容接口；
- DeepSeek、Kimi 等兼容服务；
- Anthropic 专用 SDK 分支；
- OpenAI/Azure 特定推理参数；
- 温度、最大 Token、Top P、思考模式。

### 12.2 Skill 热加载

每次 AI 请求都会重新读取：

```text
skills/mfg-cost-data/SKILL.md
```

并计算内容哈希版本。修改后无需重启。

字段字典通过工具按需读取：

```text
skills/mfg-cost-data/reference/dimensions.md
skills/mfg-cost-data/reference/facts.md
```

设计请求每次读取：

```text
skills/slide-design/SKILL.md
```

Skill 缺失或正文为空时，AI 接口应返回不可用，不允许在没有业务约束的情况下继续编造分析。

### 12.3 自动洞察与页面口径尚未完全统一

当前需要记住：

- 经营概览、CVP、SKU 页面已共用 `vw_sales_profit_base`；
- AI 自动洞察部分路径仍直接使用 `fact_sales."销售价格"`；
- 预算上年实际销售收入也仍读 `fact_sales."销售价格"`；
- 库存自动洞察没有完全复用库存页面的期间和仓库逻辑。

修改这些地方时要先决定是保持现状还是统一口径，并同步测试和文档。

### 12.4 会话和报告隔离

- AI 对话按 `owner_user_id` 和数据范围隔离；
- 报告始终按 `owner_user_id` 隔离；
- 管理员也不能直接列出其他用户报告；
- 长会话通过滚动摘要控制上下文，消息原记录保留并用 `evicted` 标记；
- 设计模型不直接访问数据库，只消费 A 的分析结果和当前报告 HTML。

### 12.5 研报设计流水线（2026-08-18）

接口：`POST /api/ai/design`（SSE 流式）。设计模型角色 `designer`，Skill 文件默认 `skills/slide-design/SKILL.md`（配置项 `Design:SkillFile`）。

**模式**

| mode | 行为 |
|---|---|
| 默认（创意） | 完整 Skill 作 system prompt；按来源单元分批调用 LLM |
| `economy` | 只注入 Skill 中 `<!-- ECONOMY_CORE_START -->`…`END` 段，Token 更省 |
| `ultra` | 跳过 LLM，直接用 `UltraEconomyDeckRenderer` 固定 SAP 模板 |
| `refine` | 微调已有 HTML（可指定单页） |

**分批与校验（`DesignDeckCompleteness.cs`）**

1. `BuildUnits`：把 A 的分析 Markdown 拆成带来源编号 `Uxx` 的单元。
2. `BuildBatches`：按字符预算合并为若干批；每批独立生成 `<section class="slide">`。
3. `BuildBatchPrompt`：每批附完整性硬约束；其中第 8、9 条为对比度与布局（须与 Skill 铁律 4 一致）。
4. `ValidateBatch`：检查来源覆盖、数字完整性、截断等。
5. **对比度**：`ExtractCompleteSlides` 后对每页执行 `FixSectionContrast`（浅底误用白字/浅绿字改深字）。
6. **布局重试**（仅创意模式）：`GetLayoutContrastRetryFeedback` 检测 `position:absolute` 或残留浅底浅字；失败则整批重做并附反馈。
7. **Fallback**：批仍失败时，`UltraEconomyDeckRenderer.RenderBatchFallback` 用固定模板兜底，保证可投影。
8. **断点续传**：进度写入 `ai_design_draft`；已通过批次直接拼接，不重复生成。

**规则分工（改设计问题时先看这里）**

| 层级 | 位置 | 职责 |
|---|---|---|
| 模型规范 | `skills/slide-design/SKILL.md` | 铁律 1–4、版式、图表、调色板；改排版规则**优先改 Skill** |
| 运行时硬约束 | `BuildBatchPrompt` 第 8–9 条 | 与 Skill 措辞保持一致，批级提醒 |
| 程序兜底 | `FixSectionContrast`、`GetLayoutContrastRetryFeedback` | 修已生成 HTML、触发重试；**不要**在 Skill 里重复实现细节 |
| 前端展示 | `slideHtml.js` → `fixSlideContrastElement` | 预览/导出时再修一遍对比度；与后端规则对齐 |

**前端 UX（`Ai.vue` + `SlideDeck.vue`）**

- 设计进行中可用「停止设计」：`AbortController` 中断 SSE；后端 `RequestAborted` 时 `AiAbuseGuard` 立即释放 AI 并发槽位。
- 设计完成后可「打开幻灯片」；关闭 overlay 后按钮仍可用（`openDeck` 重开）。
- 「⛶ 全屏演示」：`SlideDeck` 对 `.deck-stage` 调浏览器 Fullscreen API。
- 点击遮罩**不会**关闭 deck，避免误关后无法重开。

**只改 Skill 时的部署**：`scp -i D:\mgy\.deploy\finance-cloud\id_ed25519` 覆盖 `/opt/finance-system/skills/slide-design/`，无需编译重启（见 [`云端部署说明.md`](云端部署说明.md) §4.1）。

**改 `.cs` 或前端时的部署**：走完整构建包 `deck-design-ux-20260818-v1` 同类流程；manifest 见 `.deploy/finance-cloud/<tag>/deployment-manifest.txt`。

## 13. 高风险写操作

### 13.1 明细导入

导入流程不是简单上传：

1. 限制为 fact/dim 业务表；
2. 校验文件类型、大小和表头；
3. 先在事务中模拟；
4. 返回校验结果，要求二次确认；
5. 正式导入前锁表；
6. 保存整表 CSV 快照；
7. `replace` 会清空目标表；
8. 导入后做业务校验并记录 `app_data_import_log`；
9. 每表最多保留最近 10 个导入前快照。

销售导入会自动匹配价格和标准成本。缺有效标准成本时整批拒绝，不能让零成本销售进入利润分析。

CSV 往返兼容规则：

- 系统导出本身按真实字段数生成标准 CSV，不主动追加空列；
- WPS/Excel 若使用或格式化过最后一个空白列，重新保存时可能把整列写成每行末尾的逗号；
- `NormalizeTrailingEmptyCsvColumns` 在表头校验和表级规范化之前执行；
- 仅当末尾表头为空、且所有被丢弃单元格都为空白时才删除这些列；
- 任一附加单元格存在内容时保持原文件并返回表头不一致，禁止静默丢数据；
- `dim_standard_hours` 的有效字段为 `元件品号、工序、单位工时、品名`，`单位工时(h)` 和全角括号写法也会映射到 `单位工时`；
- 自动清理后预检响应返回 `csvNormalized=true`，正式导入仍必须经过二次确认、快照和业务校验。

### 13.2 销售成本重算

- 必须指定单一月份；
- 先预检；
- 必须全部匹配销售日期有效标准成本；
- 正式执行前备份整张销售表；
- 事务内加锁；
- 重新写四项成本快照、成本版本和状态；
- 任何未匹配记录都会拒绝整个重算。

### 13.3 预算内置模板种子

这是当前系统最需要警惕的行为之一。

每次后端启动都会调用：

```csharp
BudgetEndpoints.SeedManufacturingTemplates(state)
```

该方法先删除所有 `builtin=true` 模板关联的：

- `budget_entry`
- `budget_batch`
- `budget_assignment`
- `budget_template`

然后重新创建费用预算和收入预算模板。

所以内置模板中的已填预算、审批批次和分发记录会在重启时被清除。不要把它当成普通无损种子。如果要修复，必须先设计数据迁移和兼容策略，不能直接调整删除顺序。

### 13.4 数据库备份和恢复演练

- 使用可重复读只读事务和 `pg_export_snapshot()`；
- `pg_dump` 使用同一快照；
- 记录表集合和各表行数；
- 保存文件大小、SHA-256 和元数据；
- 恢复演练创建一次性数据库，用 `pg_restore` 恢复后比对快照清单；
- 恢复演练需要专用 `finance_backup_operator` NOLOGIN CREATEDB 角色，并通过独立的 `financebackup` 登录账号与 `Backup:AdminConnectionString` 使用；日常 `financeapp` 账号不得成为该角色成员；
- 绝不能在生产源库上直接做覆盖恢复；
- 当前系统做的是临时库恢复演练，不是自动覆盖生产库。

## 14. 关键业务口径速记

详细内容不要在这里重复维护，以 `系统数据取值逻辑说明.md` 为准。新 AI 至少要知道：

1. 销售收入不是永远等于 `fact_sales."销售价格"`，页面统一底表有快照、成交单价和价格历史三层优先级。
2. 销售利润使用销售发生时的四项成本快照，不随当前标准成本自动变化。
3. 制造费用进入管理营业成本；营业税金及附加、管理、销售、财务费用在毛利后扣减。
4. SKU 盈利会分摊制造费用和期间费用；无收入月份会产生无法分摊差额。
5. 库存同时展示来源金额和标准金额；缺映射/缺成本保留为空并降低覆盖率，不能补 0。
6. 原材料库存沿用来源金额；半成品和成品才走库存成本映射。
7. 成品生产卡片三项成本统一取入库日期有效的成品标准成本；标准人工 = 机加人工 + 包装人工。包装薪资与机加支援包装仅作为实际人工分摊参考，不进入成品标准成本卡片。
8. 人工分摊按月份 + 用工性质逐池勾稽，容差为 `MAX(1 小时, 出勤 × 2%)`。
9. 委外价格匹配优先价目表，单据价只是回退；退货反向冲减。
10. 预算清空单元格会删除记录，保存 0 是明确的零预算。

## 15. 容易踩坑的现状

### 15.1 大文件和重复逻辑

- `Program.cs` 很大，搜索时优先用接口路径、表名、返回字段定位；
- 不要进行无关的大范围格式化；
- 经营、AI、预算中存在相似但不完全相同的利润计算；
- 改一个指标前先搜索全项目，确认是否有页面、AI、预算、测试和文档的重复实现。

### 15.2 新旧接口并存

- 库存：新 `/api/inventory2`，旧 `/api/inventory`；
- 预算：新 `/api/budget/*` 引擎，旧 `/api/budget`；
- 概览：当前 `OverviewMetrics.vue`，另有旧页面文件。

不要因为旧代码更短就误改旧路径。

### 15.3 前后端存在两层权限

新增模块若只改 `App.vue`，后端可能返回 403；若只改后端，前端可能不显示入口。至少同步：

- `App.vue.groups`
- `App.vue.scopeAllows`
- `SecurityGuard.RequiredModule`
- `DataScopeGuard`
- 管理员/角色内部检查
- 测试

### 15.4 部分数据无法可靠切片

生产和部分库存源缺少公司/厂区字段。不要用产品名、仓库猜测或前缀推断替代正式维度，除非用户明确要求并补齐数据治理方案。

### 15.5 视图和 Skill 都会影响最终结果

- 页面口径主要由 SQL 视图/查询决定；
- AI 回答同时受 Skill 约束；
- 只改后端不改 Skill，AI 仍可能按旧口径回答；
- 只改 Skill 不改后端，页面数字不会变化。

### 15.6 模型“启用”字段当前不是硬选择条件

见 12.1。修改模型选择时，要补测试覆盖 enabled、角色、默认模型和无 Key 的组合。

### 15.7 启动成功不等于迁移完整

启动 DDL 失败会写日志，但服务可能继续运行。数据库结构修改后必须验证目标表、列、索引、视图和角色。

### 15.8 当前工作区可能有未提交修改

项目经常在脏工作区继续开发。接手时：

- 先 `git status --short`；
- 只修改任务范围内文件；
- 不使用 `git reset --hard`、`git checkout --` 清理用户改动；
- 不把无关修改混进同一补丁；
- 新增迁移前检查是否已有同日未跟踪迁移。

### 15.9 关联列现场规范化可能让索引失效

2026-08-15 的线上事故已经证明：在销售价格、标准成本、SKU 盈利的相关子查询连接条件中直接使用 `upper(btrim(列))`，会使现有普通索引失效，接口从亚秒/约 2 秒退化到 20–83 秒。

后续如果必须实现忽略大小写或首尾空格匹配，应优先：

1. 导入时清洗并保存规范化值；
2. 或新增经过验证的表达式索引/持久化规范化列；
3. 用生产量级数据执行 `EXPLAIN (ANALYZE, BUFFERS)`；
4. 部署脚本对销售分析和 SKU 盈利设置响应时间阈值，超限自动回滚。

禁止再次把函数包裹后的列直接放进高频相关连接并全量部署。

## 16. 常见修改任务的完整清单

### 16.1 新增一个分析指标

1. 确认业务定义和空值含义；
2. 确认事实表、维度、期间和公司/厂区范围；
3. 优先复用统一视图；
4. 后端返回原始分子、分母、结果和数据来源；
5. 前端只做展示需要的二次计算；
6. 检查 0、负数、缺失、退货、多期间；
7. 检查公司范围和受限账号；
8. 更新数据取值文档；
9. 如 AI 会使用，更新 Skill；
10. 添加静态/接口回归测试。

### 16.2 新增一个页面

1. 新建 Vue 页面；
2. 在 `api.js` 增加 API；
3. 在 `App.vue` 增加懒加载和菜单；
4. 决定是否使用 period/company/warehouse；
5. 增加权限码或复用现有码；
6. 后端增加接口；
7. 修改 `SecurityGuard.RequiredModule`；
8. 修改 `DataScopeGuard`；
9. 加管理员/业务角色校验；
10. 增加测试和 README/read.md 模块说明。

### 16.3 修改数据库结构

1. 先检查实库结构；
2. 新增有日期前缀的迁移 SQL；
3. 决定是否同步加入启动兼容 DDL；
4. 确认云端应用账号权限；
5. 确认 AI/备份专用角色；
6. 更新视图、索引和约束；
7. 更新字段字典、导入模板、数据质量规则；
8. 测试旧数据升级和新库初始化；
9. 检查启动日志，不能只看 health。

### 16.4 修改导入字段

同步检查：

- `Program.cs` 表头映射和校验；
- `templates/`；
- CSV/WPS 兼容脚本；
- 数据字典；
- 预检响应；
- 覆盖/追加行为；
- 导入前快照；
- 数据质量规则；
- 集成测试。

CSV 导入至少覆盖以下回归用例：

- 标准列数的原始导出文件可直接预检；
- 经 WPS 保存、每行末尾多一个空白列的文件可自动清理；
- 附加列存在实际内容时必须拒绝；
- 带逗号、双引号、单元格换行和 GB18030 编码的文件不被破坏；
- 预检后目标表行数保持不变，正式导入仍需要确认。

### 16.5 修改 AI

同步检查：

- 分析 Skill；
- 字段 reference；
- AI SQL 允许表；
- 数据范围临时视图；
- 自动洞察；
- 模型角色选择；
- SSE 事件格式；
- 熊猫助手和 AI 历史；
- 风险/额度审计；
- 报告和设计 Skill。

## 17. 测试与验证

### 17.1 默认安全测试

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1
```

默认模式：

- 构建后端；
- 构建前端到临时目录；
- 检查前后端和数据库健康；
- 执行匿名/错误登录等只读安全检查；
- 执行前端、后端、迁移脚本静态回归；
- 不成功登录；
- 不创建报告、会话、模型配置；
- 不调用导入/重算写接口；
- 不调用真实 AI。

只运行只读检查、不重复构建：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1 -SkipBuild
```

### 17.2 集成测试

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1 `
  -SkipBuild -Integration -ConfirmMutations
```

集成模式会：

- 登录并创建服务器会话；
- 调用事务回滚的导入预检；
- 可能创建临时报告、对话、模型配置；
- 尝试清理临时资源；
- 不应在生产数据库或不可丢弃数据库上执行。

真实模型测试还需显式增加：

```text
-LiveModel
```

这会产生外部调用和费用，不能默认执行。

### 17.3 单独构建

后端：

```powershell
D:\mgy\.dotnet\dotnet.exe build .\backend\FinanceApi.csproj -c Debug
```

前端：

```powershell
cd frontend
npm run build
```

### 17.4 改动后的最低检查

- `dotnet build` 无错误；
- `npm run build` 无错误；
- 默认只读测试通过；
- `/api/health` 返回数据库正常；
- 浏览器检查受影响页面；
- 管理员、普通账号、公司范围、场地范围至少检查相关类型；
- 查看后端错误日志；
- 数据库改动检查真实表/列/视图/角色；
- 指标改动与 `系统数据取值逻辑说明.md` 一致；
- AI 口径改动与 Skill 一致。

## 18. 当前已知问题和待治理项

1. 内置预算数据会在后端重启时被种子逻辑删除并重建。
2. `Program.cs` 过大，分析接口、导入、认证、AI 和迁移耦合在同一文件。
3. SQL 迁移文件没有统一自动执行/版本登记机制。
4. README、AI Skill 和实库存在表数量及部分口径漂移。
5. AI 自动洞察、预算上年实际与统一销售盈利底表尚未全部统一。
6. 模型选择没有过滤 `enabled`。
7. 生产等数据缺少可靠公司/厂区维度，受限账号只能安全拒绝。
8. README 记录机加工时标准匹配率曾约为 44%；这是数据覆盖问题，使用前应重新查询确认当前比例。
9. 备份仍需同步到异机或对象存储，单机备份不能替代灾备。
10. 上云前必须核对 HTTPS、Secure Cookie、AllowedOrigins、持久化审计 HMAC、密钥环和分布式限流。

## 19. 新 AI 开始工作的最小检查表

```text
[ ] 我已查看 git status，没有覆盖用户未提交修改
[ ] 我知道当前页面是否走新接口还是旧接口
[ ] 我查过真实表/列，不是凭字段名猜测
[ ] 我读过系统数据取值逻辑说明
[ ] 我确认了模块权限和数据范围
[ ] 我确认写操作是否有事务、备份和二次确认
[ ] 我确认是否需要同步 AI Skill、字段字典和 pnl.json（研报设计另查 slide-design Skill 与 BuildBatchPrompt 是否一致）
[ ] 我没有输出数据库密码、模型 Key、Token 或密钥文件
[ ] 我运行了后端构建、前端构建和默认只读测试
[ ] 我检查了受影响页面和后端错误日志
```

## 20. 重要文档入口

- [`README.md`](README.md)：项目简介和启动概览
- [`CHANGELOG.md`](CHANGELOG.md)：版本改动
- [`系统数据取值逻辑说明.md`](系统数据取值逻辑说明.md)：20 个模块的字段取值和公式
- [`tests/README.md`](tests/README.md)：测试模式和副作用
- [`skills/README.md`](skills/README.md)：AI Skill 加载机制
- [`skills/mfg-cost-data/SKILL.md`](skills/mfg-cost-data/SKILL.md)：AI 经营分析规则
- [`skills/mfg-cost-data/reference/facts.md`](skills/mfg-cost-data/reference/facts.md)：事实表字段
- [`skills/mfg-cost-data/reference/dimensions.md`](skills/mfg-cost-data/reference/dimensions.md)：维度表字段
- [`skills/mfg-cost-data/pnl.json`](skills/mfg-cost-data/pnl.json)：预算利润表配置
- [`skills/slide-design/SKILL.md`](skills/slide-design/SKILL.md)：AI 研报设计规则（含铁律 4 对比度）
- [`skills/slide-design/references/sap-fico-visual-system.md`](skills/slide-design/references/sap-fico-visual-system.md)：SAP FICO 视觉 token 与校验清单
- [`monitoring-long-task-20260825-v1/deployment-manifest.txt`](../.deploy/finance-cloud/monitoring-long-task-20260825-v1/deployment-manifest.txt)：当前腾讯云前后端部署、验证和回滚记录
- [`云端部署说明.md`](云端部署说明.md)：SSH 密钥、Skill 热更新、完整部署流程
- [`tools/start_finance_system.ps1`](tools/start_finance_system.ps1)：真实启动流程
