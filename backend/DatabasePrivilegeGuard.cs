using Dapper;
using Npgsql;

public static class DatabasePrivilegeGuard
{
    public static async Task EnsureLeastPrivilegeAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(cancellationToken);
        var state = await db.QuerySingleAsync<RuntimeRoleState>(new CommandDefinition(@"
            WITH RECURSIVE parent_roles(role_oid) AS (
                SELECT membership.roleid
                FROM pg_auth_members membership
                WHERE membership.member = (SELECT oid FROM pg_roles WHERE rolname=current_user)
                UNION
                SELECT membership.roleid
                FROM pg_auth_members membership
                JOIN parent_roles parent ON parent.role_oid=membership.member
            )
            SELECT current_user AS ""UserName"",
                   role.rolcanlogin AS ""CanLogin"",
                   role.rolsuper AS ""IsSuperuser"",
                   role.rolcreatedb AS ""CanCreateDatabase"",
                   role.rolcreaterole AS ""CanCreateRole"",
                   role.rolinherit AS ""InheritsPrivileges"",
                   role.rolreplication AS ""CanReplicate"",
                   role.rolbypassrls AS ""BypassesRowSecurity"",
                   database.datdba=role.oid AS ""OwnsDatabase"",
                   EXISTS(
                       SELECT 1
                       FROM pg_namespace namespace
                       WHERE namespace.nspname NOT LIKE 'pg_%'
                         AND namespace.nspname<>'information_schema'
                         AND has_schema_privilege(current_user,namespace.oid,'CREATE')
                   ) AS ""CanCreateSchemaObjects"",
                   EXISTS(
                       SELECT 1
                       FROM parent_roles membership
                       JOIN pg_roles parent ON parent.oid=membership.role_oid
                       WHERE parent.rolsuper OR parent.rolcreatedb OR parent.rolcreaterole
                          OR parent.rolreplication OR parent.rolbypassrls
                   ) AS ""CanAssumeDangerousRole"",
                   (
                       SELECT count(*)::int
                       FROM pg_class object
                       JOIN pg_namespace namespace ON namespace.oid=object.relnamespace
                       WHERE namespace.nspname='public'
                         AND object.relkind IN ('r','p','v','m','S','f')
                         AND object.relowner=role.oid
                   ) AS ""OwnedBusinessObjects""
            FROM pg_roles role
            JOIN pg_database database ON database.datname=current_database()
            WHERE role.rolname=current_user",
            cancellationToken: cancellationToken));

        var violations = new List<string>();
        if (!state.CanLogin) violations.Add("不是独立登录账号");
        if (state.IsSuperuser) violations.Add("拥有超级管理员权限");
        if (state.CanCreateDatabase) violations.Add("可创建数据库");
        if (state.CanCreateRole) violations.Add("可创建或修改角色");
        if (state.InheritsPrivileges) violations.Add("会自动继承成员角色权限");
        if (state.CanReplicate) violations.Add("拥有复制权限");
        if (state.BypassesRowSecurity) violations.Add("可绕过行级安全");
        if (state.OwnsDatabase) violations.Add("是业务数据库所有者");
        if (state.CanCreateSchemaObjects) violations.Add("可创建或替换业务架构对象");
        if (state.CanAssumeDangerousRole) violations.Add("可切换到高权限角色");
        if (state.OwnedBusinessObjects > 0) violations.Add($"拥有 {state.OwnedBusinessObjects} 个业务对象");

        if (violations.Count > 0)
            throw new InvalidOperationException(
                $"数据库运行账号 {state.UserName} 权限过高，系统已拒绝启动：{string.Join("；", violations)}。请使用 financeapp 最小权限账号。");

        Console.WriteLine($"[database-security] runtime role {state.UserName} passed least-privilege checks");
    }

    sealed record RuntimeRoleState(
        string UserName,
        bool CanLogin,
        bool IsSuperuser,
        bool CanCreateDatabase,
        bool CanCreateRole,
        bool InheritsPrivileges,
        bool CanReplicate,
        bool BypassesRowSecurity,
        bool OwnsDatabase,
        bool CanCreateSchemaObjects,
        bool CanAssumeDangerousRole,
        int OwnedBusinessObjects);
}
