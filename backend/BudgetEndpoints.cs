using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// 预算填报引擎：模板驱动的动态预算网格。
//  模板用 JSONB 描述「维度 + 度量 + 周期」，明细按 维度取值×月×版本 存入 budget_entry。
public static partial class BudgetEndpoints
{
    // ── 挂载所有预算端点 ──
    public static void MapBudgetEndpoints(this WebApplication app, AppState state)
    {
        var g = app.MapGroup("/api/budget");

        // ===== 模板列表 =====
        g.MapGet("/templates", async (HttpContext ctx) =>
        {
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            var user = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            var openByTpl = new Dictionary<int, List<object>>();
            await using (var oc = new NpgsqlCommand(@"SELECT template_id, year, version, count(*) slices, count(*) FILTER (WHERE status IN ('submitted','approved')) locked
                FROM budget_batch GROUP BY template_id, year, version ORDER BY year DESC, version", c))
            { await using var ord = await oc.ExecuteReaderAsync(); while (await ord.ReadAsync()) { int tid = ord.GetInt32(0); if (!openByTpl.TryGetValue(tid, out var lst)) openByTpl[tid] = lst = new(); lst.Add(new { year = ord.GetInt32(1), version = ord.GetString(2), slices = ord.GetInt64(3), locked = ord.GetInt64(4) > 0 }); } }
            var visClause = isAdmin ? "" : " AND (created_by=@u OR EXISTS(SELECT 1 FROM budget_assignment a WHERE a.template_id=budget_template.id AND a.username=@u))";
            await using var cmd = new NpgsqlCommand("SELECT id,name,scope,dims,measures,builtin,published,ai_rationale,updated_at,source_type,created_by FROM budget_template WHERE status='active'" + visClause + " ORDER BY builtin DESC, id", c);
            if (!isAdmin) cmd.Parameters.AddWithValue("u", user);
            await using var rd = await cmd.ExecuteReaderAsync();
            var list = new List<object>();
            while (await rd.ReadAsync())
            {
                var dims = JsonSerializer.Deserialize<List<DimDef>>(rd.GetString(3), J) ?? new();
                var measures = JsonSerializer.Deserialize<List<MeasureDef>>(rd.GetString(4), J) ?? new();
                int id = rd.GetInt32(0); var createdBy = rd.IsDBNull(10) ? null : rd.GetString(10);
                list.Add(new { id, name = rd.GetString(1), scope = rd.GetString(2), builtin = rd.GetBoolean(5), published = rd.GetBoolean(6),
                    rationale = (isAdmin || createdBy == user) ? (rd.IsDBNull(7) ? null : rd.GetString(7)) : null,
                    updatedAt = rd.GetDateTime(8), sourceType = rd.IsDBNull(9) ? "系统新建" : rd.GetString(9),
                    dims = dims.Select(d => new { d.label, count = d.options.Count }),
                    measures = measures.Select(m => new { m.label, m.unit }),
                    openTasks = openByTpl.GetValueOrDefault(id, new List<object>()) });
            }
            return Results.Ok(new { ok = true, templates = list, versions = Versions });
        });

        // ===== 单模板完整定义 =====
        g.MapGet("/template/{id:int}", async (HttpContext ctx, int id) =>
        {
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            var user = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            if (!isAdmin)
            {
                var (_, allowed, distributed) = await GetScope(c, id, user, isAdmin);
                if (distributed) { if (allowed == null || allowed.Count == 0) return Results.Json(new { ok = false, error = "无权访问该模板" }, statusCode: 403); }
                else if (await NonDistributedOwnerDenied(c, id, user) is string tplDeny) return Results.Json(new { ok = false, error = tplDeny }, statusCode: 403);
            }
            await using var cmd = new NpgsqlCommand("SELECT name,scope,period,dims,measures,actual_map,published,builtin FROM budget_template WHERE id=@id", c);
            cmd.Parameters.AddWithValue("id", id);
            await using var rd = await cmd.ExecuteReaderAsync();
            if (!await rd.ReadAsync()) return Results.NotFound(new { ok = false, error = "模板不存在" });
            JsonNode? dimsN = null, measN = null, amN = null;
            try { dimsN = rd.IsDBNull(3) ? null : JsonNode.Parse(rd.GetString(3)); } catch { }
            try { measN = rd.IsDBNull(4) ? null : JsonNode.Parse(rd.GetString(4)); } catch { }
            try { amN = rd.IsDBNull(5) ? null : JsonNode.Parse(rd.GetString(5)); } catch { }
            return Results.Ok(new { ok = true, template = new { id, name = rd.GetString(0), scope = rd.GetString(1), period = rd.GetString(2), dims = dimsN, measures = measN, actualMap = amN, published = rd.GetBoolean(6), builtin = rd.GetBoolean(7) } });
        });

        // ===== 编制批次 =====
        g.MapGet("/batches", async (HttpContext ctx, int templateId) =>
        {
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            var user = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            var (partKey, allowed, distributed) = await GetScope(c, templateId, user, isAdmin);
            if (!isAdmin)
            {
                if (distributed) { if (allowed == null || allowed.Count == 0) return Results.Json(new { ok = false, error = "无权访问该模板" }, statusCode: 403); }
                else if (await NonDistributedOwnerDenied(c, templateId, user) is string batchDeny) return Results.Json(new { ok = false, error = batchDeny }, statusCode: 403);
            }
            bool sliceFilter = !isAdmin && distributed && allowed != null;
            await using var cmd = new NpgsqlCommand(@"SELECT e.year,e.version,COUNT(*) n,COALESCE(SUM(e.amount),0) total,MAX(e.updated_at) upd,
                    COALESCE(b.status,'draft') status, b.owner, b.submitted_by, b.approved_by
                FROM budget_entry e LEFT JOIN budget_batch b ON b.template_id=e.template_id AND b.year=e.year AND b.version=e.version AND b.slice = COALESCE(e.dim_values->>@pk,'')
                WHERE e.template_id=@t" + (sliceFilter ? " AND e.dim_values->>@pk = ANY(@sl)" : "") + " GROUP BY e.year,e.version,b.status,b.owner,b.submitted_by,b.approved_by ORDER BY e.year DESC, e.version", c);
            cmd.Parameters.AddWithValue("t", templateId);
            cmd.Parameters.AddWithValue("pk", (object)(partKey ?? ""));
            if (sliceFilter) cmd.Parameters.AddWithValue("sl", allowed!.ToArray());
            await using var rd = await cmd.ExecuteReaderAsync();
            var list = new List<object>();
            while (await rd.ReadAsync())
                list.Add(new { year = rd.GetInt32(0), version = rd.GetString(1), cells = rd.GetInt64(2), total = rd.GetDecimal(3), updatedAt = rd.GetDateTime(4),
                    status = rd.GetString(5), owner = rd.IsDBNull(6) ? null : rd.GetString(6), submittedBy = rd.IsDBNull(7) ? null : rd.GetString(7), approvedBy = rd.IsDBNull(8) ? null : rd.GetString(8) });
            return Results.Ok(new { ok = true, batches = list });
        });

        // ===== 取网格：模板 + 行 + 12 月 + 回填 =====
        g.MapGet("/grid", async (HttpContext ctx, int templateId, int year, string? version, int? offset, int? limit, string? slice) =>
        {
            var ver = string.IsNullOrWhiteSpace(version) ? Versions[0] : version!;
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            (string name, string scope, string period, List<DimDef> dims, List<MeasureDef> measures)? tpl = null;
            await using (var cmd = new NpgsqlCommand("SELECT name,scope,period,dims,measures FROM budget_template WHERE id=@id AND status='active'", c))
            { cmd.Parameters.AddWithValue("id", templateId); await using var rd = await cmd.ExecuteReaderAsync();
                if (await rd.ReadAsync()) tpl = (rd.GetString(0), rd.GetString(1), rd.GetString(2), JsonSerializer.Deserialize<List<DimDef>>(rd.GetString(3), J) ?? new(), JsonSerializer.Deserialize<List<MeasureDef>>(rd.GetString(4), J) ?? new()); }
            if (tpl is null) return Results.NotFound(new { ok = false, error = "模板不存在" });
            var (name, scope0, period, dims, measures) = tpl.Value;

            var user = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            var (pdimKey, allowed, distributed) = await GetScope(c, templateId, user, isAdmin);
            if (!distributed && !isAdmin && await NonDistributedOwnerDenied(c, templateId, user) is string gridDeny)
                return Results.Json(new { ok = false, error = gridDeny }, statusCode: 403);
            DimDef? pdim = pdimKey != null ? dims.FirstOrDefault(d => d.key == pdimKey) : null;
            var sliceVals = new List<string>();
            if (distributed && pdim != null) sliceVals = pdim.options.Select(o => o.value).Where(v => isAdmin || (allowed != null && allowed.Contains(v))).ToList();
            bool noAssignment = distributed && !isAdmin && sliceVals.Count == 0;
            string curSlice = "";
            if (distributed) { curSlice = slice ?? ""; if (string.IsNullOrEmpty(curSlice) || !sliceVals.Contains(curSlice)) curSlice = sliceVals.FirstOrDefault() ?? ""; }
            bool sliceFilter = distributed && pdimKey != null && !string.IsNullOrEmpty(curSlice);

            var columns = dims.SelectMany(d => (d.columns != null && d.columns.Count > 0) ? d.columns : new List<string> { d.label }).ToList();
            var allRows = BuildRows(dims);
            if (sliceFilter) allRows = allRows.Where(r => r.dimValues.GetValueOrDefault(pdimKey!, "") == curSlice).ToList();
            else if (noAssignment) allRows = new List<RowDef>();
            int total = allRows.Count;
            int off = Math.Max(0, offset ?? 0); int lim = Math.Clamp(limit ?? 100, 1, 500);
            var pageRows = allRows.Skip(off).Take(lim).ToList();
            var pageKeys = pageRows.Select(r => r.key).ToHashSet();
            var months = Enumerable.Range(1, 12).Select(m => $"{year}-{m:D2}").ToList();

            var values = new Dictionary<string, Dictionary<string, Dictionary<string, decimal>>>();
            var totals = new Dictionary<string, Dictionary<string, decimal>>();
            var grand = new Dictionary<string, decimal>();
            if (!noAssignment)
            {
                string entSql = "SELECT dim_values,period,measure,amount FROM budget_entry WHERE template_id=@t AND year=@y AND version=@v" + (sliceFilter ? " AND dim_values->>@dk = @sv" : "");
                await using var cmd = new NpgsqlCommand(entSql, c);
                cmd.Parameters.AddWithValue("t", templateId); cmd.Parameters.AddWithValue("y", year); cmd.Parameters.AddWithValue("v", ver);
                if (sliceFilter) { cmd.Parameters.AddWithValue("dk", pdimKey!); cmd.Parameters.AddWithValue("sv", curSlice); }
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                {
                    var per = rd.GetString(1); var mea = rd.GetString(2); var amt = rd.IsDBNull(3) ? 0m : rd.GetDecimal(3);
                    if (!totals.TryGetValue(mea, out var tp)) totals[mea] = tp = new();
                    tp[per] = tp.GetValueOrDefault(per, 0m) + amt;
                    grand[mea] = grand.GetValueOrDefault(mea, 0m) + amt;
                    var key = RowKey(dims, JsonSerializer.Deserialize<Dictionary<string, string>>(rd.GetString(0), J) ?? new());
                    if (!pageKeys.Contains(key)) continue;
                    if (!values.TryGetValue(key, out var pm)) values[key] = pm = new();
                    if (!pm.TryGetValue(per, out var mm)) pm[per] = mm = new();
                    mm[mea] = amt;
                }
            }
            string status = "draft"; string? bOwner = null, bSub = null, bAppr = null, bComment = null;
            await using (var bc = new NpgsqlCommand("SELECT status,owner,submitted_by,approved_by,comment FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v AND slice=@s", c))
            { bc.Parameters.AddWithValue("t", templateId); bc.Parameters.AddWithValue("y", year); bc.Parameters.AddWithValue("v", ver); bc.Parameters.AddWithValue("s", curSlice);
                await using var brd = await bc.ExecuteReaderAsync(); if (await brd.ReadAsync()) { status = brd.GetString(0); bOwner = brd.IsDBNull(1)?null:brd.GetString(1); bSub = brd.IsDBNull(2)?null:brd.GetString(2); bAppr = brd.IsDBNull(3)?null:brd.GetString(3); bComment = brd.IsDBNull(4)?null:brd.GetString(4); } }
            var sliceStatus = new Dictionary<string, string>();
            if (distributed) { await using var sc = new NpgsqlCommand("SELECT slice,status FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v", c);
                sc.Parameters.AddWithValue("t", templateId); sc.Parameters.AddWithValue("y", year); sc.Parameters.AddWithValue("v", ver);
                await using var srd = await sc.ExecuteReaderAsync(); while (await srd.ReadAsync()) sliceStatus[srd.GetString(0)] = srd.GetString(1); }
            var labelOf = pdim != null ? pdim.options.ToDictionary(o => o.value, o => (o.labels != null && o.labels.Count > 0) ? string.Join(" · ", o.labels) : o.label) : new Dictionary<string, string>();
            var slices = sliceVals.Select(v => new { value = v, label = labelOf.GetValueOrDefault(v, v), status = sliceStatus.GetValueOrDefault(v, "draft") }).ToList();
            bool canEdit = !distributed || isAdmin || (allowed != null && allowed.Contains(curSlice));

            return Results.Ok(new { ok = true, year, version = ver, status, total, offset = off, limit = lim,
                batch = new { owner = bOwner, submittedBy = bSub, approvedBy = bAppr, comment = bComment },
                template = new { id = templateId, name, scope = scope0, period, dims = dims.Select(d => new { d.key, d.label }), measures },
                scope = new { distributed, dimKey = pdimKey, dimLabel = pdim?.label, slice = curSlice, canEdit, isAdmin, noAssignment, slices },
                months, columns, rows = pageRows, values, totals, grand });
        });

        // ===== 保存网格 =====
        g.MapPut("/grid", async (HttpContext ctx, BudgetSaveReq req) =>
        {
            if (req.templateId <= 0 || req.year < 2000 || req.year > 2100) return Results.BadRequest(new { ok = false, error = "参数错误" });
            var ver = string.IsNullOrWhiteSpace(req.version) ? Versions[0] : req.version!;
            if (!Versions.Contains(ver)) return Results.BadRequest(new { ok = false, error = "无效的预算版本" });
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            List<DimDef> gdims; List<MeasureDef> gmeasures;
            await using (var chk = new NpgsqlCommand("SELECT dims,measures FROM budget_template WHERE id=@id AND status='active'", c))
            { chk.Parameters.AddWithValue("id", req.templateId); await using var crd = await chk.ExecuteReaderAsync();
                if (!await crd.ReadAsync()) return Results.NotFound(new { ok = false, error = "模板不存在" });
                gdims = JsonSerializer.Deserialize<List<DimDef>>(crd.GetString(0), J) ?? new(); gmeasures = JsonSerializer.Deserialize<List<MeasureDef>>(crd.GetString(1), J) ?? new(); }
            var dimKeySet = gdims.Select(d => d.key).ToHashSet();
            var measureKeySet = gmeasures.Select(m => m.key).ToHashSet();
            var optByKey = gdims.Where(d => d.options != null && d.options.Count > 0).ToDictionary(d => d.key, d => d.options.Select(o => o.value).ToHashSet());
            var validMonths = Enumerable.Range(1, 12).Select(m => $"{req.year}-{m:D2}").ToHashSet();
            var user = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            var (pdimKey, allowed, distributed) = await GetScope(c, req.templateId, user, isAdmin);
            if (!distributed && !isAdmin && await NonDistributedOwnerDenied(c, req.templateId, user, "填报") is string saveDeny)
                return Results.Json(new { ok = false, error = saveDeny }, statusCode: 403);
            string slice = distributed ? (req.slice ?? "") : "";
            if (distributed && !isAdmin)
            { if (allowed == null || allowed.Count == 0) return Results.Json(new { ok = false, error = "尚未给你分发填报范围" }, statusCode: 403);
                if (string.IsNullOrEmpty(slice) || !allowed.Contains(slice)) return Results.Json(new { ok = false, error = "无权填报该范围" }, statusCode: 403); }

            var cellsIn = req.cells ?? new();
            var touchedSlices = new HashSet<string>();
            foreach (var cell in cellsIn)
            {
                if (cell.dimValues == null || cell.dimValues.Count != dimKeySet.Count || !cell.dimValues.Keys.All(dimKeySet.Contains))
                    return Results.BadRequest(new { ok = false, error = "存在维度键与模板不一致的单元格" });
                if (string.IsNullOrWhiteSpace(cell.measure) || !measureKeySet.Contains(cell.measure!))
                    return Results.BadRequest(new { ok = false, error = "存在非法度量的单元格" });
                if (string.IsNullOrWhiteSpace(cell.period) || !validMonths.Contains(cell.period!))
                    return Results.BadRequest(new { ok = false, error = "存在非法期间的单元格" });
                if (cell.amount != null)
                    foreach (var kv in cell.dimValues)
                        if (optByKey.TryGetValue(kv.Key, out var vs) && !vs.Contains(kv.Value))
                            return Results.BadRequest(new { ok = false, error = "存在维度取值不在模板选项内的单元格" });
                string cellSlice = distributed && pdimKey != null ? cell.dimValues.GetValueOrDefault(pdimKey, "") : "";
                if (distributed && !isAdmin && cellSlice != slice)
                    return Results.Json(new { ok = false, error = "存在超出你负责范围的单元格" }, statusCode: 403);
                touchedSlices.Add(cellSlice);
            }
            touchedSlices.Add(slice);
            foreach (var sl in touchedSlices)
            {
                var stSl = await CurStatus(c, req.templateId, req.year, ver, sl);
                if (stSl is "submitted" or "approved")
                    return Results.Json(new { ok = false, error = stSl == "approved" ? "涉及已批准锁定的切片" : "涉及已提交待审的切片" }, statusCode: 403);
            }

            await using var tx = await c.BeginTransactionAsync();
            try
            {
                foreach (var sl in touchedSlices)
                {
                    string? lockSt;
                    await using (var lc = new NpgsqlCommand("SELECT status FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v AND slice=@s FOR UPDATE", c, tx))
                    { lc.Parameters.AddWithValue("t", req.templateId); lc.Parameters.AddWithValue("y", req.year); lc.Parameters.AddWithValue("v", ver); lc.Parameters.AddWithValue("s", sl); lockSt = await lc.ExecuteScalarAsync() as string; }
                    if (lockSt is "submitted" or "approved") { await tx.RollbackAsync(); return Results.Json(new { ok = false, error = lockSt == "approved" ? "涉及已批准锁定的切片" : "涉及已提交待审的切片" }, statusCode: 403); }
                }
                int n = 0;
                foreach (var cell in req.cells ?? new())
                {
                    if (cell.dimValues is null || string.IsNullOrWhiteSpace(cell.period) || string.IsNullOrWhiteSpace(cell.measure)) continue;
                    var dvJson = JsonSerializer.Serialize(cell.dimValues);
                    if (cell.amount is null)
                    {
                        await using var del = new NpgsqlCommand("DELETE FROM budget_entry WHERE template_id=@t AND year=@y AND version=@v AND dim_values=@dv::jsonb AND period=@p AND measure=@m", c, tx);
                        del.Parameters.AddWithValue("t", req.templateId); del.Parameters.AddWithValue("y", req.year); del.Parameters.AddWithValue("v", ver);
                        del.Parameters.AddWithValue("dv", dvJson); del.Parameters.AddWithValue("p", cell.period!); del.Parameters.AddWithValue("m", cell.measure!);
                        await del.ExecuteNonQueryAsync();
                    }
                    else
                    {
                        await using var up = new NpgsqlCommand(@"INSERT INTO budget_entry(template_id,year,version,dim_values,period,measure,amount) VALUES(@t,@y,@v,@dv::jsonb,@p,@m,@a)
                            ON CONFLICT (template_id,year,version,dim_values,period,measure) DO UPDATE SET amount=@a, updated_at=now()", c, tx);
                        up.Parameters.AddWithValue("t", req.templateId); up.Parameters.AddWithValue("y", req.year); up.Parameters.AddWithValue("v", ver);
                        up.Parameters.AddWithValue("dv", dvJson); up.Parameters.AddWithValue("p", cell.period!); up.Parameters.AddWithValue("m", cell.measure!); up.Parameters.AddWithValue("a", cell.amount.Value);
                        await up.ExecuteNonQueryAsync();
                    }
                    n++;
                }
                await using (var ub = new NpgsqlCommand("INSERT INTO budget_batch(template_id,year,version,slice,status,owner,updated_at) VALUES(@t,@y,@v,@s,'draft',@u,now()) ON CONFLICT(template_id,year,version,slice) DO UPDATE SET status=CASE WHEN budget_batch.status='rejected' THEN 'draft' ELSE budget_batch.status END, updated_at=now()", c, tx))
                { ub.Parameters.AddWithValue("t", req.templateId); ub.Parameters.AddWithValue("y", req.year); ub.Parameters.AddWithValue("v", ver); ub.Parameters.AddWithValue("s", slice); ub.Parameters.AddWithValue("u", user); await ub.ExecuteNonQueryAsync(); }
                await tx.CommitAsync();
                return Results.Ok(new { ok = true, saved = n });
            }
            catch (Exception ex) { await tx.RollbackAsync(); Console.Error.WriteLine($"[budget tx] {ex}"); return Results.BadRequest(new { ok = false, error = "操作失败" }); }
        });

        // ===== 复制切片 =====
        g.MapPost("/copy", async (HttpContext ctx) =>
        {
            var b = await ReadBody(ctx);
            int t = b?["templateId"]?.GetValue<int>() ?? 0; int fy = b?["fromYear"]?.GetValue<int>() ?? 0; var fv = b?["fromVersion"]?.GetValue<string>() ?? "";
            int ty = b?["toYear"]?.GetValue<int>() ?? 0; var tv = b?["toVersion"]?.GetValue<string>() ?? Versions[0];
            if (t <= 0 || fy == 0 || ty == 0) return Results.BadRequest(new { ok = false, error = "参数错误" });
            if (!Versions.Contains(tv)) return Results.BadRequest(new { ok = false, error = "无效的目标预算版本" });
            var user = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            var (pdimKey, allowed, distributed) = await GetScope(c, t, user, isAdmin);
            bool scoped = distributed && !isAdmin;
            string[] allowedArr = allowed?.ToArray() ?? Array.Empty<string>();
            if (scoped && (pdimKey == null || allowedArr.Length == 0)) return Results.Json(new { ok = false, error = "尚未给你分发填报范围" }, statusCode: 403);
            if (!distributed && !isAdmin && await NonDistributedOwnerDenied(c, t, user, "复制") is string copyDeny) return Results.Json(new { ok = false, error = copyDeny }, statusCode: 403);
            string sliceCond = scoped ? " AND dim_values->>@pk = ANY(@sl)" : "";

            await using (var stc = new NpgsqlCommand("SELECT 1 FROM budget_batch WHERE template_id=@t AND year=@ty AND version=@tv AND status IN ('submitted','approved')" + (scoped ? " AND slice = ANY(@sl)" : "") + " LIMIT 1", c))
            { stc.Parameters.AddWithValue("t", t); stc.Parameters.AddWithValue("ty", ty); stc.Parameters.AddWithValue("tv", tv); if (scoped) stc.Parameters.AddWithValue("sl", allowedArr); if (await stc.ExecuteScalarAsync() is not null) return Results.Json(new { ok = false, error = "目标预算已有提交/批准的切片" }, statusCode: 403); }

            await using var tx = await c.BeginTransactionAsync();
            try
            {
                bool blocked = false;
                await using (var lk = new NpgsqlCommand("SELECT status FROM budget_batch WHERE template_id=@t AND year=@ty AND version=@tv" + (scoped ? " AND slice = ANY(@sl)" : "") + " FOR UPDATE", c, tx))
                { lk.Parameters.AddWithValue("t", t); lk.Parameters.AddWithValue("ty", ty); lk.Parameters.AddWithValue("tv", tv); if (scoped) lk.Parameters.AddWithValue("sl", allowedArr);
                    await using var lrd = await lk.ExecuteReaderAsync(); while (await lrd.ReadAsync()) { var st = lrd.GetString(0); if (st is "submitted" or "approved") { blocked = true; break; } } }
                if (blocked) { await tx.RollbackAsync(); return Results.Json(new { ok = false, error = "目标预算已有提交/批准的切片" }, statusCode: 403); }

                await using (var cp = new NpgsqlCommand(@"INSERT INTO budget_entry(template_id,year,version,dim_values,period,measure,amount)
                    SELECT template_id,@ty,@tv,dim_values,(@ty::text || '-' || right(period,2)),measure,amount FROM budget_entry WHERE template_id=@t AND year=@fy AND version=@fv" + sliceCond + @" ON CONFLICT (template_id,year,version,dim_values,period,measure) DO UPDATE SET amount=EXCLUDED.amount, updated_at=now()", c, tx))
                { cp.Parameters.AddWithValue("t", t); cp.Parameters.AddWithValue("fy", fy); cp.Parameters.AddWithValue("fv", fv); cp.Parameters.AddWithValue("ty", ty); cp.Parameters.AddWithValue("tv", tv);
                    if (scoped) { cp.Parameters.AddWithValue("pk", pdimKey!); cp.Parameters.AddWithValue("sl", allowedArr); } await cp.ExecuteNonQueryAsync(); }

                if (distributed && pdimKey != null)
                {
                    await using var ub = new NpgsqlCommand(@"INSERT INTO budget_batch(template_id,year,version,slice,status,owner,updated_at)
                        SELECT @t,@ty,@tv, slice, 'draft', @u, now() FROM (SELECT DISTINCT COALESCE(dim_values->>@pk,'') AS slice FROM budget_entry WHERE template_id=@t AND year=@ty AND version=@tv" + sliceCond + @") x
                        ON CONFLICT(template_id,year,version,slice) DO UPDATE SET status=CASE WHEN budget_batch.status='rejected' THEN 'draft' ELSE budget_batch.status END, updated_at=now()", c, tx);
                    ub.Parameters.AddWithValue("t", t); ub.Parameters.AddWithValue("ty", ty); ub.Parameters.AddWithValue("tv", tv); ub.Parameters.AddWithValue("u", user); ub.Parameters.AddWithValue("pk", pdimKey);
                    if (scoped) ub.Parameters.AddWithValue("sl", allowedArr); await ub.ExecuteNonQueryAsync();
                }
                else
                {
                    await using var ub = new NpgsqlCommand("INSERT INTO budget_batch(template_id,year,version,slice,status,owner,updated_at) VALUES(@t,@ty,@tv,'','draft',@u,now()) ON CONFLICT(template_id,year,version,slice) DO UPDATE SET status=CASE WHEN budget_batch.status='rejected' THEN 'draft' ELSE budget_batch.status END, updated_at=now()", c, tx);
                    ub.Parameters.AddWithValue("t", t); ub.Parameters.AddWithValue("ty", ty); ub.Parameters.AddWithValue("tv", tv); ub.Parameters.AddWithValue("u", user); await ub.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync(); return Results.Ok(new { ok = true });
            }
            catch (Exception ex) { await tx.RollbackAsync(); Console.Error.WriteLine($"[budget tx] {ex}"); return Results.BadRequest(new { ok = false, error = "操作失败" }); }
        });

        // ===== 工作流：提交 =====
        g.MapPost("/submit", async (HttpContext ctx) =>
        {
            var b = await ReadBody(ctx);
            int t = b?["templateId"]?.GetValue<int>() ?? 0; int y = b?["year"]?.GetValue<int>() ?? 0; var v = b?["version"]?.GetValue<string>() ?? Versions[0];
            var sl = b?["slice"]?.GetValue<string>() ?? "";
            if (t <= 0 || y < 2000 || y > 2100) return Results.BadRequest(new { ok = false, error = "参数错误" });
            if (!Versions.Contains(v)) return Results.BadRequest(new { ok = false, error = "无效的预算版本" });
            var u = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            if (await FillAccessDenied(c, t, sl, u, isAdmin) is string deny) return Results.Json(new { ok = false, error = deny }, statusCode: 403);
            var st = await CurStatus(c, t, y, v, sl);
            if (st is "submitted" or "approved") return Results.BadRequest(new { ok = false, error = "当前状态不可提交" });
            await using var cmd = new NpgsqlCommand(@"INSERT INTO budget_batch(template_id,year,version,slice,status,owner,submitted_by,submitted_at,comment,updated_at)
                VALUES(@t,@y,@v,@sl,'submitted',@u,@u,now(),NULL,now()) ON CONFLICT(template_id,year,version,slice) DO UPDATE SET status='submitted', submitted_by=@u, submitted_at=now(), comment=NULL, updated_at=now() WHERE budget_batch.status IN ('draft','rejected')", c);
            cmd.Parameters.AddWithValue("t", t); cmd.Parameters.AddWithValue("y", y); cmd.Parameters.AddWithValue("v", v); cmd.Parameters.AddWithValue("sl", sl); cmd.Parameters.AddWithValue("u", u);
            return await cmd.ExecuteNonQueryAsync() > 0 ? Results.Ok(new { ok = true, status = "submitted" }) : Results.BadRequest(new { ok = false, error = "当前状态不可提交" });
        });

        // ===== 工作流：批准 =====
        g.MapPost("/approve", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员可审批" }, statusCode: 403);
            var b = await ReadBody(ctx);
            int t = b?["templateId"]?.GetValue<int>() ?? 0; int y = b?["year"]?.GetValue<int>() ?? 0; var v = b?["version"]?.GetValue<string>() ?? Versions[0];
            var cmt = b?["comment"]?.GetValue<string>(); var sl = b?["slice"]?.GetValue<string>() ?? "";
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            await using var _yl = await YearLock(c, y);
            string? curStatus = null, submittedBy = null;
            await using (var sc = new NpgsqlCommand("SELECT status, submitted_by FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v AND slice=@sl", c))
            { sc.Parameters.AddWithValue("t", t); sc.Parameters.AddWithValue("y", y); sc.Parameters.AddWithValue("v", v); sc.Parameters.AddWithValue("sl", sl);
                await using var rd = await sc.ExecuteReaderAsync(); if (await rd.ReadAsync()) { curStatus = rd.GetString(0); submittedBy = rd.IsDBNull(1) ? null : rd.GetString(1); } }
            if ((curStatus ?? "draft") != "submitted") return Results.BadRequest(new { ok = false, error = "只有已提交的预算可批准" });
            var approver = ctx.User.Identity?.Name ?? "admin";
            int upd;
            await using (var cmd = new NpgsqlCommand("UPDATE budget_batch SET status='approved', approved_by=@u, approved_at=now(), comment=@c, updated_at=now() WHERE template_id=@t AND year=@y AND version=@v AND slice=@sl AND status='submitted'", c))
            { cmd.Parameters.AddWithValue("u", approver); cmd.Parameters.AddWithValue("c", (object?)cmt ?? DBNull.Value);
                cmd.Parameters.AddWithValue("t", t); cmd.Parameters.AddWithValue("y", y); cmd.Parameters.AddWithValue("v", v); cmd.Parameters.AddWithValue("sl", sl);
                upd = await cmd.ExecuteNonQueryAsync(); }
            return upd > 0 ? Results.Ok(new { ok = true, status = "approved" }) : Results.BadRequest(new { ok = false, error = "只有已提交的预算可批准" });
        });

        // ===== 工作流：驳回 =====
        g.MapPost("/reject", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员可驳回" }, statusCode: 403);
            var b = await ReadBody(ctx);
            int t = b?["templateId"]?.GetValue<int>() ?? 0; int y = b?["year"]?.GetValue<int>() ?? 0; var v = b?["version"]?.GetValue<string>() ?? Versions[0];
            var cmt = b?["comment"]?.GetValue<string>(); var sl = b?["slice"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(cmt)) return Results.BadRequest(new { ok = false, error = "请填写驳回意见" });
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("UPDATE budget_batch SET status='rejected', comment=@c, updated_at=now() WHERE template_id=@t AND year=@y AND version=@v AND slice=@sl AND status='submitted'", c);
            cmd.Parameters.AddWithValue("c", cmt); cmd.Parameters.AddWithValue("t", t); cmd.Parameters.AddWithValue("y", y); cmd.Parameters.AddWithValue("v", v); cmd.Parameters.AddWithValue("sl", sl);
            return await cmd.ExecuteNonQueryAsync() > 0 ? Results.Ok(new { ok = true, status = "rejected" }) : Results.BadRequest(new { ok = false, error = "只有已提交的预算可驳回" });
        });

        // ===== 工作流：解锁/撤回 =====
        g.MapPost("/reopen", async (HttpContext ctx) =>
        {
            var b = await ReadBody(ctx);
            int t = b?["templateId"]?.GetValue<int>() ?? 0; int y = b?["year"]?.GetValue<int>() ?? 0; var v = b?["version"]?.GetValue<string>() ?? Versions[0];
            var sl = b?["slice"]?.GetValue<string>() ?? "";
            var u = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            if (await FillAccessDenied(c, t, sl, u, isAdmin) is string deny) return Results.Json(new { ok = false, error = deny }, statusCode: 403);
            await using var _yl = await YearLock(c, y);
            var st = await CurStatus(c, t, y, v, sl);
            string? owner = null;
            await using (var oc = new NpgsqlCommand("SELECT owner FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v AND slice=@sl", c))
            { oc.Parameters.AddWithValue("t", t); oc.Parameters.AddWithValue("y", y); oc.Parameters.AddWithValue("v", v); oc.Parameters.AddWithValue("sl", sl); owner = await oc.ExecuteScalarAsync() as string; }
            bool allow = isAdmin ? (st is "approved" or "submitted") : (st == "submitted" && owner == u);
            if (!allow) return Results.Json(new { ok = false, error = isAdmin ? "仅可解锁已提交/已批准的预算" : "只能撤回自己提交、且尚未审批的预算" }, statusCode: 403);
            await using var cmd = new NpgsqlCommand("UPDATE budget_batch SET status='draft', updated_at=now() WHERE template_id=@t AND year=@y AND version=@v AND slice=@sl", c);
            cmd.Parameters.AddWithValue("t", t); cmd.Parameters.AddWithValue("y", y); cmd.Parameters.AddWithValue("v", v); cmd.Parameters.AddWithValue("sl", sl);
            await cmd.ExecuteNonQueryAsync();
            return Results.Ok(new { ok = true, status = "draft" });
        });

        // ===== 审批驾驶舱 =====
        g.MapGet("/approval", async (HttpContext ctx, int year, string? version) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员可查看" }, statusCode: 403);
            if (year < 2000) return Results.BadRequest(new { ok = false, error = "参数错误" });
            var ver = string.IsNullOrWhiteSpace(version) ? Versions[0] : version!;
            int py = year - 1;
            try
            {
                await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
                var tpl = new Dictionary<int, (string name, string scope, string measureKey, JsonObject? am, JsonObject? pnlMap)>();
                await using (var tc = new NpgsqlCommand("SELECT id,name,scope,measures,actual_map,pnl_map FROM budget_template WHERE status='active'", c))
                { await using var rd = await tc.ExecuteReaderAsync(); while (await rd.ReadAsync()) { var measures = JsonSerializer.Deserialize<List<MeasureDef>>(rd.GetString(3), J) ?? new(); tpl[rd.GetInt32(0)] = (rd.GetString(1), rd.GetString(2), measures.Count > 0 ? measures[0].key : "金额", rd.IsDBNull(4) ? null : JsonNode.Parse(rd.GetString(4)) as JsonObject, rd.IsDBNull(5) ? null : JsonNode.Parse(rd.GetString(5)) as JsonObject); } }
                var partKey = new Dictionary<int, string>();
                await using (var ac = new NpgsqlCommand("SELECT template_id, MIN(dim_key) FROM budget_assignment GROUP BY template_id", c))
                { await using var rd = await ac.ExecuteReaderAsync(); while (await rd.ReadAsync()) partKey[rd.GetInt32(0)] = rd.GetString(1); }
                var rows = new List<(int t, string slice, string status, string? by, string? appr, string? cmt)>();
                await using (var bc = new NpgsqlCommand("SELECT template_id,slice,status,submitted_by,approved_by,comment FROM budget_batch WHERE year=@y AND version=@v AND status IN ('submitted','approved') ORDER BY status DESC, template_id, slice", c))
                { bc.Parameters.AddWithValue("y", year); bc.Parameters.AddWithValue("v", ver); await using var rd = await bc.ExecuteReaderAsync(); while (await rd.ReadAsync()) rows.Add((rd.GetInt32(0), rd.GetString(1), rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3), rd.IsDBNull(4) ? null : rd.GetString(4), rd.IsDBNull(5) ? null : rd.GetString(5))); }

                static double? Pct(double num, double den) => den != 0 ? num / den : (double?)null;
                static double? Yoy(double b, double a) => a != 0 ? (b - a) / a : (double?)null;

                var spec = state.Pnl;
                if (spec == null) return Results.Json(new { ok = false, error = "未配置管报口径(pnl.json)" }, statusCode: 500);
                var secByScope = spec.sections.ToDictionary(x => x.scope);

                var budLine = new Dictionary<string, double>();
                var otherB = new Dictionary<string, double>();
                var submissions = new List<object>();

                // 逐批次聚合
                foreach (var s in rows)
                {
                    if (!tpl.TryGetValue(s.t, out var ti)) continue;
                    var pk = partKey.GetValueOrDefault(s.t);
                    double amt = 0; Dictionary<string, double>? bd = null;
                    if (secByScope.TryGetValue(ti.scope, out var sec) && !(ti.pnlMap?["fixedLine"]?.GetValue<string>() is string))
                    {
                        var pm = ti.pnlMap; var catDim = pm?["catDim"]?.GetValue<string>() ?? sec.catDim;
                        bd = await BudgetByCat(c, s.t, year, ver, ti.measureKey, pk, s.slice, catDim ?? "公司", pm != null ? null : sec.catJoin, pm != null ? null : sec.catDefault);
                    }
                    else amt = await SumBudget(c, s.t, year, ver, ti.measureKey, pk, s.slice);

                    if (secByScope.TryGetValue(ti.scope, out var sec2))
                    {
                        var pm = ti.pnlMap; var secLines = spec.lines.Where(l => l.section == sec2.key).ToList();
                        if (pm?["fixedLine"]?.GetValue<string>() is string fl) { budLine[fl] = budLine.GetValueOrDefault(fl) + amt; }
                        else if (bd != null)
                        {
                            var vmap = pm?["valueMap"] as JsonObject;
                            amt = bd.Values.Sum();
                            foreach (var kv in bd)
                            {
                                string? lineName = vmap != null ? vmap[kv.Key]?.GetValue<string>() : secLines.FirstOrDefault(l => l.cat == kv.Key)?.line;
                                if (lineName != null && secLines.Any(l => l.line == lineName)) budLine[lineName] = budLine.GetValueOrDefault(lineName) + kv.Value;
                                else otherB[sec2.key] = otherB.GetValueOrDefault(sec2.key) + kv.Value;
                            }
                        }
                    }
                    else amt = await SumBudget(c, s.t, year, ver, ti.measureKey, pk, s.slice);

                    var prev = await PrevActualForSlice(c, ti.am, py, pk, s.slice);
                    submissions.Add(new { templateId = s.t, templateName = ti.name, scope = ti.scope, year, version = ver, slice = s.slice, sliceLabel = s.slice == "" ? "(整表)" : s.slice, status = s.status, submittedBy = s.by, approvedBy = s.appr, comment = s.cmt, amount = amt, prevActual = prev, yoy = (prev is double pv && pv != 0) ? (amt - pv) / pv : (double?)null, pol = ti.scope == "cost" || ti.scope == "expense" ? "down" : "up" });
                }

                // 上年实际
                var actLine = new Dictionary<string, double>();
                foreach (var ln in spec.lines) actLine[ln.line] = await ActualForLine(c, ln, py);

                double SecB(string key) => spec.lines.Where(l => l.section == key).Sum(l => budLine.GetValueOrDefault(l.line)) + otherB.GetValueOrDefault(key);
                double SecA(string key) => spec.lines.Where(l => l.section == key).Sum(l => actLine.GetValueOrDefault(l.line));
                var pnl = new List<object>();
                void Emit(PnlSection sec)
                {
                    var pol = sec.scope == "revenue" ? "up" : "down";
                    pnl.Add(new { label = sec.title, kind = "group", budget = SecB(sec.key), prevActual = SecA(sec.key), yoy = Yoy(SecB(sec.key), SecA(sec.key)), pol });
                    foreach (var ln in spec.lines.Where(l => l.section == sec.key))
                        pnl.Add(new { label = ln.line, kind = "item", budget = budLine.GetValueOrDefault(ln.line), prevActual = actLine.GetValueOrDefault(ln.line), yoy = Yoy(budLine.GetValueOrDefault(ln.line), actLine.GetValueOrDefault(ln.line)), pol });
                    if (otherB.GetValueOrDefault(sec.key) != 0)
                        pnl.Add(new { label = "其他" + sec.title, kind = "item", budget = otherB[sec.key], prevActual = 0d, yoy = (double?)null, pol });
                }
                var secR = secByScope.GetValueOrDefault("revenue"); var secC = secByScope.GetValueOrDefault("cost"); var secE = secByScope.GetValueOrDefault("expense");
                double bRev = secR != null ? SecB("revenue") : 0, aRev = secR != null ? SecA("revenue") : 0;
                double bCost = secC != null ? SecB("cost") : 0, aCost = secC != null ? SecA("cost") : 0;
                double bExp = secE != null ? SecB("expense") : 0, aExp = secE != null ? SecA("expense") : 0;
                double bGP = bRev - bCost, aGP = aRev - aCost, bOP = bGP - bExp, aOP = aGP - aExp;
                if (secR != null) Emit(secR);
                if (secC != null) Emit(secC);
                pnl.Add(new { label = "毛利", kind = "subtotal", budget = bGP, prevActual = aGP, yoy = Yoy(bGP, aGP), pol = "up" });
                pnl.Add(new { label = "毛利率", kind = "ratio", budget = bCost != 0 ? Pct(bGP, bRev) : (double?)null, prevActual = aCost != 0 ? Pct(aGP, aRev) : (double?)null, pol = "up" });
                if (secE != null) Emit(secE);
                pnl.Add(new { label = "营业利润", kind = "subtotal", budget = bOP, prevActual = aOP, yoy = Yoy(bOP, aOP), pol = "up" });
                pnl.Add(new { label = "营业利润率", kind = "ratio", budget = bExp != 0 ? Pct(bOP, bRev) : (double?)null, prevActual = aExp != 0 ? Pct(aOP, aRev) : (double?)null, pol = "up" });
                pnl.Add(new { label = "费用率", kind = "ratio", budget = bExp != 0 ? Pct(bExp, bRev) : (double?)null, prevActual = aExp != 0 ? Pct(aExp, aRev) : (double?)null, pol = "down" });

                var coverage = new { revenue = rows.Any(x => tpl.GetValueOrDefault(x.t).scope == "revenue"), cost = rows.Any(x => tpl.GetValueOrDefault(x.t).scope == "cost"), expense = rows.Any(x => tpl.GetValueOrDefault(x.t).scope == "expense"), pendingCount = rows.Count(x => x.status == "submitted"), approvedCount = rows.Count(x => x.status == "approved") };
                return Results.Ok(new { ok = true, year, version = ver, py, pnl, coverage, submissions });
            }
            catch (Exception ex) { Console.Error.WriteLine($"[budget] {ex}"); return Results.Json(new { ok = false, error = "处理失败" }, statusCode: 500); }
        });

        // ===== 编制任务：开启 =====
        g.MapPost("/open", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员可开启编制" }, statusCode: 403);
            var b = await ReadBody(ctx);
            int t = b?["templateId"]?.GetValue<int>() ?? 0; int y = b?["year"]?.GetValue<int>() ?? 0; var v = b?["version"]?.GetValue<string>() ?? Versions[0];
            if (t <= 0 || y < 2000 || y > 2100) return Results.BadRequest(new { ok = false, error = "参数错误" });
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            await using var _yl = await YearLock(c, y);
            var slices = new List<string>();
            await using (var sc = new NpgsqlCommand("SELECT DISTINCT dim_value FROM budget_assignment WHERE template_id=@t", c))
            { sc.Parameters.AddWithValue("t", t); await using var rd = await sc.ExecuteReaderAsync(); while (await rd.ReadAsync()) slices.Add(rd.GetString(0)); }
            if (slices.Count == 0) slices.Add("");
            int n = 0;
            foreach (var sl in slices)
            {
                await using var ins = new NpgsqlCommand("INSERT INTO budget_batch(template_id,year,version,slice,status,updated_at) VALUES(@t,@y,@v,@s,'draft',now()) ON CONFLICT(template_id,year,version,slice) DO NOTHING", c);
                ins.Parameters.AddWithValue("t", t); ins.Parameters.AddWithValue("y", y); ins.Parameters.AddWithValue("v", v); ins.Parameters.AddWithValue("s", sl);
                n += await ins.ExecuteNonQueryAsync();
            }
            await using (var pub = new NpgsqlCommand("UPDATE budget_template SET published=true WHERE id=@t AND published=false", c))
            { pub.Parameters.AddWithValue("t", t); await pub.ExecuteNonQueryAsync(); }
            return Results.Ok(new { ok = true, opened = n, slices = slices.Count });
        });

        // ===== 撤回编制 =====
        g.MapPost("/unopen", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员可撤回编制" }, statusCode: 403);
            var b = await ReadBody(ctx);
            int t = b?["templateId"]?.GetValue<int>() ?? 0; int y = b?["year"]?.GetValue<int>() ?? 0; var v = b?["version"]?.GetValue<string>() ?? Versions[0];
            if (t <= 0 || y < 2000 || y > 2100) return Results.BadRequest(new { ok = false, error = "参数错误" });
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            await using var _yl = await YearLock(c, y);
            await using (var lk = new NpgsqlCommand("SELECT count(*) FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v AND status IN ('submitted','approved')", c))
            { lk.Parameters.AddWithValue("t", t); lk.Parameters.AddWithValue("y", y); lk.Parameters.AddWithValue("v", v);
                if (Convert.ToInt64(await lk.ExecuteScalarAsync()) > 0) return Results.Json(new { ok = false, error = "有已提交/已批准的切片，请先在审批页处理后重试" }, statusCode: 409); }
            int n;
            await using (var del = new NpgsqlCommand("DELETE FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v AND status IN ('draft','rejected')", c))
            { del.Parameters.AddWithValue("t", t); del.Parameters.AddWithValue("y", y); del.Parameters.AddWithValue("v", v); n = await del.ExecuteNonQueryAsync(); }
            return Results.Ok(new { ok = true, removed = n });
        });

        // ===== 我的编制任务 =====
        g.MapGet("/tasks", async (HttpContext ctx) =>
        {
            var user = ctx.User.Identity?.Name ?? "admin"; var isAdmin = ctx.User.IsInRole("admin");
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            var asg = new Dictionary<int, (string dimKey, HashSet<string> vals)>();
            await using (var ac = new NpgsqlCommand("SELECT template_id, dim_key, dim_value FROM budget_assignment WHERE username=@u", c))
            { ac.Parameters.AddWithValue("u", user); await using var rd = await ac.ExecuteReaderAsync(); while (await rd.ReadAsync()) { var tid = rd.GetInt32(0); if (!asg.TryGetValue(tid, out var e)) { e = (rd.GetString(1), new()); asg[tid] = e; } e.vals.Add(rd.GetString(2)); } }
            var distributed = new HashSet<int>();
            await using (var dc = new NpgsqlCommand("SELECT DISTINCT template_id FROM budget_assignment", c))
            { await using var rd = await dc.ExecuteReaderAsync(); while (await rd.ReadAsync()) distributed.Add(rd.GetInt32(0)); }
            var labelCache = new Dictionary<int, Dictionary<string, string>>();
            var tasks = new List<object>();
            await using (var bc = new NpgsqlCommand(@"SELECT b.template_id, t.name, t.scope, t.dims::text, b.year, b.version, b.slice, b.status, b.submitted_by, b.approved_by
                FROM budget_batch b JOIN budget_template t ON t.id=b.template_id AND t.status='active' ORDER BY b.year DESC, t.name, b.version, b.slice", c))
            { await using var rd = await bc.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                {
                    int tid = rd.GetInt32(0); var slice = rd.GetString(6);
                    bool access = isAdmin || (!distributed.Contains(tid) && slice == "") || (asg.TryGetValue(tid, out var a) && a.vals.Contains(slice));
                    if (!access) continue;
                    string sliceLabel = slice;
                    if (slice != "")
                    {
                        if (!labelCache.TryGetValue(tid, out var labels))
                        { labels = new(); var dims = JsonSerializer.Deserialize<List<DimDef>>(rd.GetString(3), J) ?? new(); var pk = asg.TryGetValue(tid, out var aa) ? aa.dimKey : null;
                            var pdim = pk != null ? dims.FirstOrDefault(d => d.key == pk) : dims.FirstOrDefault();
                            if (pdim != null) foreach (var o in pdim.options) labels[o.value] = (o.labels != null && o.labels.Count > 0) ? string.Join(" · ", o.labels) : o.label;
                            labelCache[tid] = labels; }
                        sliceLabel = labelCache[tid].GetValueOrDefault(slice, slice);
                    }
                    tasks.Add(new { templateId = tid, templateName = rd.GetString(1), scope = rd.GetString(2), year = rd.GetInt32(4), version = rd.GetString(5), slice, sliceLabel, status = rd.GetString(7), submittedBy = rd.IsDBNull(8) ? null : rd.GetString(8), approvedBy = rd.IsDBNull(9) ? null : rd.GetString(9) });
                } }
            return Results.Ok(new { ok = true, tasks });
        });

        // ===== 行级分发：用户列表 =====
        g.MapGet("/users", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员" }, statusCode: 403);
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT username, COALESCE(display_name,username), role FROM app_user WHERE status='启用' ORDER BY role, username", c);
            var list = new List<object>();
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) list.Add(new { username = rd.GetString(0), displayName = rd.GetString(1), role = rd.GetString(2) });
            return Results.Ok(new { ok = true, users = list });
        });

        // ===== 行级分发：读取 =====
        g.MapGet("/assignments", async (HttpContext ctx, int templateId) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员" }, statusCode: 403);
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            List<DimDef> dims = new();
            await using (var cmd = new NpgsqlCommand("SELECT dims FROM budget_template WHERE id=@id", c))
            { cmd.Parameters.AddWithValue("id", templateId); if (await cmd.ExecuteScalarAsync() is string ds) dims = JsonSerializer.Deserialize<List<DimDef>>(ds, J) ?? new(); }
            string? dimKey = null; var grouped = new Dictionary<string, List<string>>();
            await using (var cmd = new NpgsqlCommand("SELECT dim_key, dim_value, username FROM budget_assignment WHERE template_id=@t ORDER BY dim_value", c))
            { cmd.Parameters.AddWithValue("t", templateId); await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync()) { dimKey ??= rd.GetString(0); var val = rd.GetString(1); if (!grouped.TryGetValue(val, out var l)) grouped[val] = l = new(); l.Add(rd.GetString(2)); } }
            var dimsOut = dims.Select(d => new { d.key, d.label, options = d.options.Select(o => new { o.value, label = (o.labels != null && o.labels.Count > 0) ? string.Join(" · ", o.labels) : o.label }) });
            return Results.Ok(new { ok = true, dimKey, dims = dimsOut, assignments = grouped.Select(kv => new { value = kv.Key, usernames = kv.Value }) });
        });

        // ===== 行级分发：保存 =====
        g.MapPost("/assignments", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员可分发" }, statusCode: 403);
            var body = await ReadBody(ctx);
            int templateId = body?["templateId"]?.GetValue<int>() ?? 0;
            var dimKey = body?["dimKey"]?.GetValue<string>();
            if (templateId <= 0 || string.IsNullOrWhiteSpace(dimKey)) return Results.BadRequest(new { ok = false, error = "缺少模板或分发维度" });
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            List<DimDef> dims = new();
            await using (var cmd = new NpgsqlCommand("SELECT dims FROM budget_template WHERE id=@id", c))
            { cmd.Parameters.AddWithValue("id", templateId); if (await cmd.ExecuteScalarAsync() is string ds) dims = JsonSerializer.Deserialize<List<DimDef>>(ds, J) ?? new(); }
            if (!dims.Any(d => d.key == dimKey)) return Results.BadRequest(new { ok = false, error = "该维度不属于此模板" });
            await using var tx = await c.BeginTransactionAsync();
            try
            {
                await using (var del = new NpgsqlCommand("DELETE FROM budget_assignment WHERE template_id=@t", c, tx))
                { del.Parameters.AddWithValue("t", templateId); await del.ExecuteNonQueryAsync(); }
                if (body?["assignments"] is JsonArray arr)
                    foreach (var a in arr)
                    {
                        if (a is not JsonObject ao) continue;
                        var val = ao["value"]?.GetValue<string>();
                        var usernames = ao["usernames"] as JsonArray;
                        if (val == null || usernames == null) continue;
                        foreach (var u in usernames) { var un = u?.GetValue<string>(); if (un != null) { await using var ins = new NpgsqlCommand("INSERT INTO budget_assignment(template_id,dim_key,dim_value,username) VALUES(@t,@dk,@dv,@u) ON CONFLICT DO NOTHING", c, tx); ins.Parameters.AddWithValue("t", templateId); ins.Parameters.AddWithValue("dk", dimKey); ins.Parameters.AddWithValue("dv", val); ins.Parameters.AddWithValue("u", un); await ins.ExecuteNonQueryAsync(); } }
                    }
                await tx.CommitAsync(); return Results.Ok(new { ok = true });
            }
            catch (Exception ex) { await tx.RollbackAsync(); Console.Error.WriteLine($"[budget/assign] {ex}"); return Results.BadRequest(new { ok = false, error = "保存失败" }); }
        });

        // ===== 创建模板（管理员从 AI 草稿保存）=====
        g.MapPost("/templates", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员" }, statusCode: 403);
            var body = await ReadBody(ctx);
            if (body is not JsonObject jo) return Results.BadRequest(new { ok = false, error = "无效请求体" });
            var name = jo["name"]?.GetValue<string>() ?? "新模板";
            var scope = jo["scope"]?.GetValue<string>() ?? "expense";
            var dims = jo["dims"] as JsonArray ?? new();
            var measures = jo["measures"] as JsonArray ?? new();
            var actualMap = jo["actual_map"] as JsonObject;
            var rationale = jo["rationale"]?.GetValue<string>();
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            await MaterializeDims(c, state, dims);
            await using var ins = new NpgsqlCommand(@"INSERT INTO budget_template(name,scope,dims,measures,period,actual_map,source_type,ai_rationale,builtin,published,created_by)
                VALUES(@n,@s,@d::jsonb,@m::jsonb,'month',@am::jsonb,'系统新建',@r,false,false,@u) RETURNING id", c);
            ins.Parameters.AddWithValue("n", name); ins.Parameters.AddWithValue("s", scope);
            ins.Parameters.AddWithValue("d", dims.ToJsonString()); ins.Parameters.AddWithValue("m", measures.ToJsonString());
            ins.Parameters.AddWithValue("am", actualMap != null ? (object)actualMap.ToJsonString() : DBNull.Value);
            ins.Parameters.AddWithValue("r", (object?)rationale ?? DBNull.Value);
            ins.Parameters.AddWithValue("u", ctx.User.Identity?.Name ?? "admin");
            var id = await ins.ExecuteScalarAsync();
            return Results.Ok(new { ok = true, id });
        });

        // ===== 更新模板 =====
        g.MapPut("/templates/{id:int}", async (HttpContext ctx, int id) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员" }, statusCode: 403);
            var body = await ReadBody(ctx);
            if (body is not JsonObject jo) return Results.BadRequest(new { ok = false, error = "无效请求体" });
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            var dims = jo["dims"] as JsonArray ?? new();
            var measures = jo["measures"] as JsonArray ?? new();
            await MaterializeDims(c, state, dims);
            await using var up = new NpgsqlCommand("UPDATE budget_template SET name=@n,scope=@s,dims=@d::jsonb,measures=@m::jsonb,actual_map=@am::jsonb,ai_rationale=@r,updated_at=now() WHERE id=@id AND builtin=false", c);
            up.Parameters.AddWithValue("n", jo["name"]?.GetValue<string>() ?? ""); up.Parameters.AddWithValue("s", jo["scope"]?.GetValue<string>() ?? "expense");
            up.Parameters.AddWithValue("d", dims.ToJsonString()); up.Parameters.AddWithValue("m", measures.ToJsonString());
            up.Parameters.AddWithValue("am", jo["actual_map"] is JsonObject am ? (object)am.ToJsonString() : DBNull.Value);
            up.Parameters.AddWithValue("r", (object?)jo["rationale"]?.GetValue<string>() ?? DBNull.Value);
            up.Parameters.AddWithValue("id", id);
            return await up.ExecuteNonQueryAsync() > 0 ? Results.Ok(new { ok = true }) : Results.NotFound(new { ok = false, error = "模板不存在或为内置模板" });
        });

        // ===== 删除模板 =====
        g.MapDelete("/templates/{id:int}", async (HttpContext ctx, int id) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员" }, statusCode: 403);
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("UPDATE budget_template SET status='deleted' WHERE id=@id AND builtin=false", c);
            cmd.Parameters.AddWithValue("id", id);
            return await cmd.ExecuteNonQueryAsync() > 0 ? Results.Ok(new { ok = true }) : Results.NotFound(new { ok = false, error = "模板不存在或为内置模板" });
        });

        // ===== P&L 口径映射：保存 =====
        g.MapPut("/template/{id:int}/pnl-map", async (HttpContext ctx, int id) =>
        {
            if (!ctx.User.IsInRole("admin")) return Results.Json(new { ok = false, error = "仅管理员" }, statusCode: 403);
            var b = await ReadBody(ctx);
            bool clear = b is not JsonObject jo || (jo["catDim"] == null && jo["fixedLine"] == null);
            await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("UPDATE budget_template SET pnl_map=@m::jsonb, updated_at=now() WHERE id=@id", c);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("m", clear ? (object)DBNull.Value : b!.ToJsonString());
            return await cmd.ExecuteNonQueryAsync() > 0 ? Results.Ok(new { ok = true }) : Results.NotFound(new { ok = false, error = "模板不存在" });
        });
    }
}
