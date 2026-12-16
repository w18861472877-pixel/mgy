using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

public sealed class AiScopedDataTools
{
    const string RestrictedRole = "finance_ai_reader";
    readonly string _connectionString;
    readonly SemaphoreSlim _roleLock = new(1, 1);
    volatile bool _roleReady;

    static readonly Dictionary<string, string> TableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dim_material_price"] = "材料核价单",
        ["fact_sales"] = "销售明细",
        ["vw_sales_profit_base"] = "销售收入与利润统一底表",
        ["fact_standard_cost"] = "标准成本",
        ["fact_finished_goods_receipt"] = "成品入库(实际)",
        ["dim_product_price"] = "成品销售价格历史",
        ["fact_semi_finished_receipt"] = "半成品入库",
        ["fact_semi_finished_cost"] = "半成品成本BOM",
        ["fact_outsourcing_receipt"] = "委外进货",
        ["fact_purchase_detail"] = "采购明细",
        ["fact_payroll"] = "薪资明细",
        ["fact_labor_allocation"] = "人工工时分摊",
        ["fact_expense"] = "期间费用",
        ["fact_expense_detail"] = "期间费用发生明细",
        ["fact_cash_flow"] = "资金流水",
        ["fact_inventory_aging"] = "存货库龄",
        ["fact_raw_material_inventory"] = "原材料进销存",
        ["fact_semi_finished_inventory"] = "半成品进销存",
        ["fact_finished_goods_inventory"] = "成品进销存",
        ["dim_date"] = "日期维度",
        ["dim_company"] = "事业部",
        ["dim_warehouse"] = "仓库",
        ["dim_inventory_category"] = "存货类别",
        ["dim_item_master"] = "品号信息",
        ["dim_inventory_cost_mapping"] = "库存标准成本映射",
        ["dim_product"] = "成品SKU",
        ["dim_standard_hours"] = "半成品单位工时",
        ["dim_outsourcing_price"] = "委外工艺单价",
        ["dim_outsourcing_weight"] = "委外子件重量",
        ["dim_expense_structure"] = "费用结构",
        ["dim_expense_mapping"] = "费用科目与单据映射",
        ["dim_labor_activity"] = "工时去向字典",
        ["app_budget"] = "预算"
    };

    public AiScopedDataTools(string connectionString) => _connectionString = connectionString;

    public async Task EnsureDatabaseSecurityAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new NpgsqlConnection(_connectionString);
        await db.OpenAsync(cancellationToken);
        await EnsureRestrictedRoleAsync(db, cancellationToken);
    }

    public async Task<string> ListTablesAsync(DataScopePolicy policy, CancellationToken cancellationToken = default)
    {
        await using var db = new NpgsqlConnection(_connectionString);
        await db.OpenAsync(cancellationToken);
        var tables = await ReadAllowedTablesAsync(db, policy, cancellationToken);
        return JsonSerializer.Serialize(tables.Select(table => new
        {
            table = table.Name,
            中文 = TableNames.GetValueOrDefault(table.Name, ""),
            数据范围 = policy.Label
        }));
    }

    public async Task<string> GetSchemaAsync(string tables, DataScopePolicy policy, CancellationToken cancellationToken = default)
    {
        var requested = (tables ?? "")
            .Split([',', '，', ' ', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (requested.Length == 0) return "ERROR: 请提供表名(逗号分隔)";

        await using var db = new NpgsqlConnection(_connectionString);
        await db.OpenAsync(cancellationToken);
        var allowed = (await ReadAllowedTablesAsync(db, policy, cancellationToken))
            .Select(table => table.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var denied = requested.Where(table => !allowed.Contains(table)).ToArray();
        if (denied.Length > 0)
            return $"ERROR: 表/视图 {string.Join(", ", denied)} 不在当前账号可查询对象列表内，已拒绝读取结构。此错误不代表数据库对象不存在；请核对 list_tables 和账号范围，不得擅自更换业务计算口径。";

        var columns = await db.QueryAsync(new CommandDefinition(@"
            SELECT table_name AS 表, column_name AS 列, data_type AS 类型,
                   col_description(format('public.%I', table_name)::regclass, ordinal_position) AS 口径
            FROM information_schema.columns
            WHERE table_schema='public' AND table_name = ANY(@requested)
            ORDER BY table_name, ordinal_position",
            new { requested }, cancellationToken: cancellationToken));
        return JsonSerializer.Serialize(columns);
    }

    public async Task<string> RunSqlAsync(string sql, DataScopePolicy policy, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sql)) return "ERROR: 空 SQL";
        if (policy.Kind is DataScopeKind.SummaryOnly or DataScopeKind.Unknown)
            return "ERROR: 当前账号的数据范围不允许 AI 查询明细数据";

        var statement = sql.Trim().TrimEnd(';');
        var normalized = Regex.Replace(statement, @"/\*.*?\*/|--[^\r\n]*", " ", RegexOptions.Singleline);
        var lower = normalized.ToLowerInvariant();
        if (!(lower.StartsWith("select") || lower.StartsWith("with")))
            return "ERROR: 只允许 SELECT/WITH 只读查询";
        if (statement.Contains(';'))
            return "ERROR: 只允许执行一条只读查询";
        if (Regex.IsMatch(lower, @"\b(insert|update|delete|drop|alter|create|truncate|grant|revoke|copy|merge|do|call|vacuum|reindex|comment|lock|set|into|refresh)\b"))
            return "ERROR: 检测到写/DDL 关键字，已拒绝（本层仅允许只读查询）";
        if (Regex.IsMatch(normalized, @"(?ix)""?(?:public|pg_catalog|information_schema|pg_temp(?:_\d+)?)""?\s*\."))
            return "ERROR: 不允许指定数据库 schema，请使用当前数据范围内的表名";
        if (Regex.IsMatch(lower, @"\b(?:set_config|pg_sleep|pg_advisory_\w*|pg_cancel_backend|pg_terminate_backend|pg_read_\w*|pg_ls_\w*|lo_\w*|dblink\w*|nextval|setval)\s*\("))
            return "ERROR: 检测到数据库管理或有副作用的函数，已拒绝执行";

        try
        {
            await using var db = new NpgsqlConnection(_connectionString);
            await db.OpenAsync(cancellationToken);
            await EnsureRestrictedRoleAsync(db, cancellationToken);
            var allowed = await ReadAllowedTablesAsync(db, policy, cancellationToken);
            if (allowed.Count == 0) return "ERROR: 当前账号没有可供 AI 查询的数据表";

            await db.ExecuteAsync(new CommandDefinition(
                "SELECT set_config('finance.ai_scope', @scope, false)",
                new { scope = policy.Value ?? "" },
                cancellationToken: cancellationToken));

            foreach (var table in allowed)
            {
                var tableName = Quote(table.Name);
                var filter = policy.Kind switch
                {
                    DataScopeKind.Company when table.HasCompanyCn
                        => " WHERE \"公司\" = current_setting('finance.ai_scope', true)",
                    DataScopeKind.Company when table.HasCompanyEn
                        => " WHERE company = current_setting('finance.ai_scope', true)",
                    DataScopeKind.Site when table.HasWarehouseName
                        => " WHERE \"仓库名称\" LIKE current_setting('finance.ai_scope', true) || '%'",
                    DataScopeKind.Site when table.HasDeliveryWarehouse
                        => " WHERE \"交货仓库\" LIKE current_setting('finance.ai_scope', true) || '%'",
                    _ => ""
                };
                await db.ExecuteAsync(new CommandDefinition(
                    $"""
                    CREATE TEMP VIEW {tableName} AS SELECT * FROM public.{tableName}{filter};
                    GRANT SELECT ON TABLE pg_temp.{tableName} TO {RestrictedRole}
                    """,
                    cancellationToken: cancellationToken));
            }

            await using var transaction = await db.BeginTransactionAsync(cancellationToken);
            await db.ExecuteAsync(new CommandDefinition("SET TRANSACTION READ ONLY", transaction: transaction, cancellationToken: cancellationToken));
            await db.ExecuteAsync(new CommandDefinition($"SET LOCAL ROLE {RestrictedRole}", transaction: transaction, cancellationToken: cancellationToken));
            await db.ExecuteAsync(new CommandDefinition("SET LOCAL search_path = pg_temp, pg_catalog", transaction: transaction, cancellationToken: cancellationToken));
            await db.ExecuteAsync(new CommandDefinition("SET LOCAL statement_timeout = 8000", transaction: transaction, cancellationToken: cancellationToken));
            var rows = (await db.QueryAsync(new CommandDefinition(
                $"SELECT * FROM (\n{statement}\n) AS _wrap LIMIT 300",
                transaction: transaction,
                cancellationToken: cancellationToken))).ToList();
            var data = JsonSerializer.Serialize(rows);
            if (data.Length > 9000)
                data = data[..9000] + "…(结果过长已截断，请用聚合或 LIMIT 收窄)";
            return $"{{\"rows\":{rows.Count},\"data\":{data}}}";
        }
        catch (Exception ex)
        {
            return "ERROR: " + ex.Message;
        }
    }

    async Task EnsureRestrictedRoleAsync(NpgsqlConnection db, CancellationToken cancellationToken)
    {
        if (_roleReady) return;
        await _roleLock.WaitAsync(cancellationToken);
        try
        {
            if (_roleReady) return;

            var canManageRoles = await db.ExecuteScalarAsync<bool>(new CommandDefinition(@"
                SELECT rolsuper OR rolcreaterole
                FROM pg_roles
                WHERE rolname = current_user",
                cancellationToken: cancellationToken));
            var roleExists = await db.ExecuteScalarAsync<bool>(new CommandDefinition(@"
                SELECT EXISTS(SELECT 1 FROM pg_roles WHERE rolname = @role)",
                new { role = RestrictedRole },
                cancellationToken: cancellationToken));

            if (!roleExists)
            {
                if (!canManageRoles)
                    throw new InvalidOperationException(
                        $"AI 受限数据库角色 {RestrictedRole} 尚未创建，请先应用对应数据库迁移。");
                await db.ExecuteAsync(new CommandDefinition($"""
                    CREATE ROLE {RestrictedRole}
                        NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS
                    """, cancellationToken: cancellationToken));
            }

            if (canManageRoles)
            {
                await db.ExecuteAsync(new CommandDefinition($"""
                    ALTER ROLE {RestrictedRole}
                        NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;
                    REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA public FROM {RestrictedRole};
                    REVOKE ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA public FROM {RestrictedRole};
                    REVOKE ALL PRIVILEGES ON ALL FUNCTIONS IN SCHEMA public FROM {RestrictedRole}
                    """, cancellationToken: cancellationToken));

                var parentRoles = (await db.QueryAsync<string>(new CommandDefinition(@"
                    SELECT parent.rolname
                    FROM pg_auth_members membership
                    JOIN pg_roles parent ON parent.oid = membership.roleid
                    JOIN pg_roles member ON member.oid = membership.member
                    WHERE member.rolname = @role",
                    new { role = RestrictedRole },
                    cancellationToken: cancellationToken))).ToList();
                foreach (var parentRole in parentRoles)
                    await db.ExecuteAsync(new CommandDefinition(
                        $"REVOKE {Quote(parentRole)} FROM {RestrictedRole}",
                        cancellationToken: cancellationToken));
            }

            var roleState = await db.QuerySingleAsync<RestrictedRoleState>(new CommandDefinition(@"
                SELECT rolcanlogin AS ""CanLogin"",
                       rolsuper AS ""IsSuperuser"",
                       rolcreatedb AS ""CanCreateDatabase"",
                       rolcreaterole AS ""CanCreateRole"",
                       rolinherit AS ""InheritsPrivileges"",
                       rolreplication AS ""CanReplicate"",
                       rolbypassrls AS ""BypassesRowSecurity""
                FROM pg_roles
                WHERE rolname = @role",
                new { role = RestrictedRole },
                cancellationToken: cancellationToken));
            if (roleState.CanLogin
                || roleState.IsSuperuser
                || roleState.CanCreateDatabase
                || roleState.CanCreateRole
                || roleState.InheritsPrivileges
                || roleState.CanReplicate
                || roleState.BypassesRowSecurity)
                throw new InvalidOperationException($"AI 数据库角色 {RestrictedRole} 的安全属性不符合要求，已拒绝启用 SQL 工具。");

            var memberships = await db.ExecuteScalarAsync<int>(new CommandDefinition(@"
                SELECT COUNT(*)::int
                FROM pg_auth_members membership
                JOIN pg_roles member ON member.oid = membership.member
                WHERE member.rolname = @role",
                new { role = RestrictedRole },
                cancellationToken: cancellationToken));
            if (memberships > 0)
                throw new InvalidOperationException($"AI 数据库角色 {RestrictedRole} 仍继承其他角色，已拒绝启用 SQL 工具。");

            var canAssumeRestrictedRole = await db.ExecuteScalarAsync<bool>(new CommandDefinition(@"
                SELECT rolsuper OR pg_has_role(current_user, @role, 'MEMBER')
                FROM pg_roles
                WHERE rolname = current_user",
                new { role = RestrictedRole },
                cancellationToken: cancellationToken));
            if (!canAssumeRestrictedRole)
                throw new InvalidOperationException(
                    $"数据库账号 {db.UserName} 无权切换到 AI 受限角色 {RestrictedRole}，请先应用对应数据库迁移。");

            var publicDataGrants = await db.ExecuteScalarAsync<int>(new CommandDefinition(@"
                SELECT COUNT(*)::int
                FROM information_schema.table_privileges
                WHERE grantee IN ('PUBLIC', @role)
                  AND table_schema NOT IN ('pg_catalog', 'information_schema')",
                new { role = RestrictedRole },
                cancellationToken: cancellationToken));
            var executableRoutines = await db.ExecuteScalarAsync<int>(new CommandDefinition(@"
                SELECT COUNT(*)::int
                FROM information_schema.routine_privileges
                WHERE grantee IN ('PUBLIC', @role)
                  AND routine_schema NOT IN ('pg_catalog', 'information_schema')",
                new { role = RestrictedRole },
                cancellationToken: cancellationToken));
            if (publicDataGrants > 0 || executableRoutines > 0)
                throw new InvalidOperationException(
                    "数据库存在授予 PUBLIC 的业务表或函数权限，无法证明 AI 查询隔离安全，已拒绝启用 SQL 工具。");

            _roleReady = true;
        }
        finally
        {
            _roleLock.Release();
        }
    }

    async Task<List<ScopedTable>> ReadAllowedTablesAsync(
        NpgsqlConnection db,
        DataScopePolicy policy,
        CancellationToken cancellationToken)
    {
        if (policy.Kind is DataScopeKind.SummaryOnly or DataScopeKind.Unknown) return [];

        var tables = (await db.QueryAsync<ScopedTable>(new CommandDefinition(@"
            SELECT t.table_name AS ""Name"",
                   bool_or(c.column_name = '公司') AS ""HasCompanyCn"",
                   bool_or(c.column_name = 'company') AS ""HasCompanyEn"",
                   bool_or(c.column_name = '仓库名称') AS ""HasWarehouseName"",
                   bool_or(c.column_name = '交货仓库') AS ""HasDeliveryWarehouse""
            FROM information_schema.tables t
            JOIN information_schema.columns c
              ON c.table_schema = t.table_schema AND c.table_name = t.table_name
            WHERE t.table_schema = 'public'
              AND t.table_type IN ('BASE TABLE', 'VIEW')
              AND (t.table_name LIKE 'fact\_%' ESCAPE '\'
                   OR t.table_name LIKE 'dim\_%' ESCAPE '\'
                   OR t.table_name IN ('app_budget', 'vw_sales_profit_base'))
            GROUP BY t.table_name
            ORDER BY t.table_name",
            cancellationToken: cancellationToken))).ToList();

        return policy.Kind switch
        {
            DataScopeKind.Company => tables.Where(table => table.HasCompanyCn || table.HasCompanyEn).ToList(),
            DataScopeKind.Site => tables.Where(table => table.HasWarehouseName || table.HasDeliveryWarehouse).ToList(),
            DataScopeKind.All => tables,
            _ => []
        };
    }

    static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    sealed class ScopedTable
    {
        public string Name { get; init; } = "";
        public bool HasCompanyCn { get; init; }
        public bool HasCompanyEn { get; init; }
        public bool HasWarehouseName { get; init; }
        public bool HasDeliveryWarehouse { get; init; }
    }

    sealed class RestrictedRoleState
    {
        public bool CanLogin { get; init; }
        public bool IsSuperuser { get; init; }
        public bool CanCreateDatabase { get; init; }
        public bool CanCreateRole { get; init; }
        public bool InheritsPrivileges { get; init; }
        public bool CanReplicate { get; init; }
        public bool BypassesRowSecurity { get; init; }
    }
}
