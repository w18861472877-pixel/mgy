using System.Text.Json;
using System.Text.Encodings.Web;
using System.Security.Cryptography;
using Dapper;
using Npgsql;

var repository = Path.GetFullPath(args.Length > 0 ? args[0] : Environment.CurrentDirectory);
var outputDirectory = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine(repository, "..", "outputs", "bom-cost-integration"));
Directory.CreateDirectory(outputDirectory);
var config = new ConfigurationBuilder().SetBasePath(Path.Combine(repository, "backend")).AddJsonFile("appsettings.json").Build();
using var db = new NpgsqlConnection(DatabaseConnectionResolver.Resolve(config.GetConnectionString("Pg"), config));
await db.OpenAsync();
await using var transaction = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
await db.ExecuteAsync("SET TRANSACTION READ ONLY", transaction: transaction);
var records = (await db.QueryAsync<BomRecord>("SELECT id AS Id, part_no AS PartNo, product_name AS Name, version AS Version, source_file AS SourceFile, content_hash AS ContentHash, lines::text AS LinesJson FROM app_bom_version WHERE status='草稿' AND source_file='10.14 - 副本.xls' ORDER BY part_no, version DESC", transaction: transaction)).ToList();
await transaction.RollbackAsync();
var documents = records.GroupBy(x => x.PartNo).Select(x => x.First()).Select(x => new Sample(x, JsonSerializer.Deserialize<List<BomLine>>(x.LinesJson)!)).ToList();
if (documents.Count != 792) throw new InvalidOperationException($"Expected 792 imported products, found {documents.Count}; recheck sample scope before updating this test.");
var compatible = documents.Where(d => d.Lines.All(l => l.Attribute.Contains("采购") || l.Attribute.Contains("自制") || l.Attribute.Contains("委外")))
    .Where(d => d.Lines.GroupBy(l => l.PartNo).All(g => g.Select(l => l.Unit).Distinct().Count() == 1))
    .Where(d => d.Lines.Where(l => !l.Attribute.Contains("采购")).GroupBy(l => l.Name).All(g => g.Select(l => l.Unit).Distinct().Count() == 1)).ToList();
var chosen = new List<(string Reason, Sample Sample)>();
void Pick(string reason, Func<Sample, int> rank)
{
    var next = compatible.Where(d => chosen.All(s => s.Sample.Record.PartNo != d.Record.PartNo)).OrderByDescending(rank).ThenBy(d => d.Record.PartNo).First();
    chosen.Add((reason, next));
}
Pick("最深层级，覆盖祖先用量逐层传递", d => d.Lines.Max(x => x.Level) * 10000 + d.Lines.Count);
Pick("非1底数最多，覆盖采购底数特殊分支", d => d.Lines.Count(x => x.Level > 0 && x.BaseQuantity != 1) * 10000 + d.Lines.Count);
Pick("有损耗的行最多，覆盖材料与委外不同损耗口径", d => d.Lines.Count(x => x.LossPercent > 0) * 10000 + d.Lines.Count);
Pick("委外属性行最多，覆盖委外本行和自制子件", d => d.Lines.Count(x => x.Attribute.Contains("委外")) * 10000 + d.Lines.Count);
Pick("多数量行最多，覆盖非1用量和重复品号", d => d.Lines.Count(x => x.Level > 0 && x.Quantity != 1) * 10000 + d.Lines.Count);

var runs = chosen.Select(s => Run(s.Reason, "真实已导入BOM结构；全部价格/工时/重量均为TEST_ONLY受控值", s.Sample.Record, s.Sample.Lines)).ToList();
var edge = new List<BomLine>
{
    new(1,0,null,"TEST-ROOT","测试根件","自制件","","个",0,0,30),
    new(2,1,0,"TEST-BUY-PARENT","测试采购父件","采购件","","个",10,10,20),
    new(3,2,1,"TEST-BUY-CHILD","测试采购子件","采购件","","个",2,4,10),
    new(4,2,1,"TEST-SELF","测试自制件","自制件","","个",3,7,15),
    new(5,3,3,"TEST-OUT","测试委外件","委外加工件","","个",2,5,5),
    new(6,4,4,"TEST-LEAF","测试采购叶件","采购件","","个",4,8,12),
    new(7,1,0,"TEST-SELF","测试自制件","自制件","","个",2,2,7)
};
runs.Add(Run("补充边界：用量=底数≠1、采购父件仍展开、委外与自制底数忽略、根行损耗、重复品号", "完全合成边界数据，仅作算法验证", new(0, "TEST-ROOT", "合成边界", 0, "TEST_ONLY", "", ""), edge));
var output = new { Purpose = "TEST_ONLY 同输入算法对账，不能作为真实核价、报价或发布标准成本", CreatedAt = DateTimeOffset.Now, ReadOnlyDatabase = true, ImportedProductCount = documents.Count, RealSampleCount = chosen.Count, RoundingTolerance = 0.000001m, Tests = runs };
var file = Path.Combine(outputDirectory, "旧新算法同输入_受控对账输入与CSharp结果.json");
File.WriteAllText(file, JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
Console.WriteLine(JsonSerializer.Serialize(new { file, RealProducts = chosen.Select(x => x.Sample.Record.PartNo), Runs = runs.Count, Complete = runs.Count(x => x.NewResult.Complete), Issues = runs.SelectMany(x => x.NewResult.Issues).ToList() }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

static RunResult Run(string reason, string provenance, BomRecord record, List<BomLine> lines)
{
    var data = new BomCostData();
    const string start = "2000-01-01";
    const string machine = "TEST_ONLY_机加";
    const string packing = "TEST_ONLY_包装";
    const string piece = "TEST_ONLY_按件";
    const string mass = "TEST_ONLY_按重量";
    data.Rates.Add(new("TEST-M", machine, "机加人工", "元/小时", 41.23m, start, ""));
    data.Rates.Add(new("TEST-P", packing, "包装人工", "元/小时", 18.5m, start, ""));
    var partIndex = 0;
    foreach (var node in lines.DistinctBy(x => x.PartNo))
    {
        partIndex++;
        data.Materials.Add(new(node.PartNo, node.Unit, 1.2345m + partIndex % 17 * 0.113m, start, "", "TEST_ONLY-"+partIndex, "TEST_ONLY供应商", "普票", 0m, "IN_MEMORY", partIndex));
        data.Hours.Add(new(node.PartNo, machine, 0.03125m + partIndex % 7 * 0.0075m));
        data.Hours.Add(new(node.PartNo, packing, 0.0125m + partIndex % 5 * 0.00125m));
        data.Routes.Add(new(node.PartNo, "TEST-M", machine, "厂内"));
        // Packing deliberately has hours without an in-house route: legacy bills it anyway.
        data.Routes.Add(new(node.PartNo, "TEST-PIECE", piece, "委外"));
        data.Routes.Add(new(node.PartNo, "TEST-MASS", mass, "委外"));
        data.Weights.Add(new(node.PartNo, node.Name, 0.625m + partIndex % 9 * 0.125m, "KG", "启用"));
    }
    foreach (var node in lines.Where(x => !x.Attribute.Contains("采购")).DistinctBy(x => x.Name))
        data.Outsourcing.Add(new("TEST-PIECE", piece, "TEST_ONLY供应商", node.Name, "按件", node.Unit, 2.345m, start, "", "TEST_ONLY", "启用"));
    data.Outsourcing.Add(new("TEST-MASS", mass, "TEST_ONLY供应商", "", "按重量", "KG", 3.125m, start, "", "TEST_ONLY", "启用"));
    var result = BomCostCalculator.Calculate(lines, data, new DateOnly(2026, 10, 16), "purchase");
    var metrics = new { Lines = lines.Count, MaxLevel = lines.Max(x => x.Level), NonOneQuantity = lines.Count(x => x.Level > 0 && x.Quantity != 1), NonOneBase = lines.Count(x => x.Level > 0 && x.BaseQuantity != 1), EqualQuantityAndBaseAboveOne = lines.Count(x => x.Level > 0 && x.Quantity == x.BaseQuantity && x.Quantity > 1), LossRows = lines.Count(x => x.LossPercent > 0), OutsourceRows = lines.Count(x => x.Attribute.Contains("委外")), RepeatedPartRows = lines.Count - lines.Select(x => x.PartNo).Distinct().Count() };
    var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(lines))));
    return new(record.PartNo, record.Name, record.Id, record.Version, record.SourceFile, record.ContentHash, hash, reason, provenance, metrics, lines, data, result);
}
record BomRecord(long Id, string PartNo, string Name, int Version, string SourceFile, string ContentHash, string LinesJson);
record Sample(BomRecord Record, List<BomLine> Lines);
record RunResult(string PartNo, string Name, long DatabaseVersionId, int Version, string SourceFile, string DatabaseContentHash, string SnapshotSha256, string Reason, string Provenance, object Metrics, List<BomLine> Bom, BomCostData Data, BomCostResult NewResult);
