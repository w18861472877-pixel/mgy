using System.Text;
using System.Text.Json;
int passed = 0;
void Check(bool result, string name) { if (!result) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
string header = string.Join(',', BomImport.Headers) + "\n";
string root = "0,P,,成品,自制件,,个,0,0,0\n";
string child = ".1,P,C,子件,采购件,,KG,1.25,1,2.5\n";
BomImportResult Read(string body) => BomImport.Read(Encoding.UTF8.GetBytes(header + body), "test.csv");
var ok = Read(root + child + "..2,P,D,配件,采购件,,个,2,1,0\n" + child);
Check(ok.Errors.Count == 0 && ok.Documents.Count == 1, "valid tree");
Check(ok.Documents[0].Lines[2].Parent == 1 && ok.Documents[0].Lines[3].Parent == 0, "parent references survive sibling reset");
Check(ok.Documents[0].Lines.Count == 4, "repeated BOM children are NOT deduplicated");
Check(ok.Documents[0].Lines[1].Quantity == 1.25m, "decimal quantity exact");
Check(Read(root + child.Replace(",1,2.5", ",0,2.5")).Errors.Any(x => x.Row == 3 && x.Message.Contains("底数")), "reject zero base with source row");
Check(Read(root + child.Replace(".1,", "..2,")).Errors.Count > 0, "reject skipped level");
Check(Read(child).Errors.Count > 0, "reject missing root");
Check(Read(root + child.Replace("P,C", "P,P")).Errors.Count > 0, "reject ancestor cycle");
Check(Read(root + child.Replace(",1.25,", ",NaN,")).Errors.Count > 0, "reject nonnumeric quantity");
Check(Read(root + child.Replace(",1.25,", ",-1,")).Errors.Count > 0, "reject negative quantity");
Check(Read(root + child.Replace(".1,P", ".1,OTHER")).Errors.Count > 0, "reject inconsistent main item");
var duplicated = Read(root + child + root + child);
Check(duplicated.Documents.Count == 1 && duplicated.DuplicateDocuments == 1, "identical documents deduplicated independent of source row");
Check(Read(root + child + root + child.Replace("1.25", "2.5")).Errors.Count > 0, "conflicting documents block batch");
var exported = BomImport.Export(ok.Documents[0].Lines);
var roundTrip = BomImport.Read(Encoding.UTF8.GetBytes(exported), "test.csv");
Check(roundTrip.Errors.Count == 0 && roundTrip.Documents[0].Hash == ok.Documents[0].Hash, "export round trip preserves BOM meaning");
Check(Read(root + child.Replace("子件", "\"子件,带逗号\"")).Documents[0].Lines[1].Name == "子件,带逗号", "quoted CSV field");
List<List<string>> rates = [BomBaseData.LaborHeaders.ToList(), ["118","包装","包装人工","元/小时","18","",""], ["118","包装","包装人工","元/小时","18","",""]];
var normalized = BomBaseData.Normalize("dim_labor_rate", rates, out var removed);
Check(removed == 1 && normalized.Contains("\"18\",,"), "exact duplicates merged, empty dates preserved");
rates[2][4] = "20";
try { BomBaseData.Normalize("dim_labor_rate", rates, out _); throw new Exception("expected conflict"); }
catch (InvalidDataException ex) { Check(ex.Message.Contains("第 3 行") && ex.Message.Contains("第 2 行") && ex.Message.Contains("工艺编号=118") && ex.Message.Contains("清空数据库表不能消除"), "conflicts identify file rows and keys and explain clearing cannot fix them"); }
MaterialPurchaseChecks.Run(Check);
StandardHoursChecks.Run(Check);
if (args.Length > 0 && args[0] != "--material" && args[0] != "--unit-price")
{
    var actual = BomImport.Read(File.ReadAllBytes(args[0]), args[0]);
    Console.WriteLine($"ERP rows={actual.InputRows}, products={actual.Documents.Count}, errors={actual.Errors.Count}, duplicates={actual.DuplicateDocuments}");
    if (args.Length > 1) File.WriteAllText(args[1], JsonSerializer.Serialize(actual.Errors, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}
BomCostChecks.Run(Check);
Console.WriteLine($"{passed} checks passed");

if(args.Length>1 && args[0]=="--material") {
 var purchase=MaterialPurchaseImport.Read(File.ReadAllBytes(args[1]));
 Check(purchase.InputRows==3218 && purchase.Rows.Select(x=>x.PartNo).Distinct().Count()==828,"actual ERP workbook rows and parts");
 Check(purchase.Errors.Count==0,"actual ERP workbook validation: "+JsonSerializer.Serialize(purchase.Errors));
 Console.WriteLine($"Receipts={purchase.Rows.Count}, special={purchase.Rows.Count(x=>x.InvoiceType=="专票")}, ordinary={purchase.Rows.Count(x=>x.InvoiceType=="普票")}");
}

var unitHeader=string.Join(',',MaterialUnitPriceImport.Headers)+"\n";
var unitRows=MaterialUnitPriceImport.Read(Encoding.UTF8.GetBytes(unitHeader+"001,材料,规格,KG,1.234567,2026-1-1,2026-2-1\n001,材料,规格,KG,2,2026-2-1,\n"),"test.csv");
Check(unitRows.Count==2 && unitRows[0].PartNo=="001" && unitRows[0].CostPrice==1.234567m,"template prices preserve identifiers and precision");
try { MaterialUnitPriceImport.Read(Encoding.UTF8.GetBytes(unitHeader+"A,材料,,KG,-1,2026-1-1,\n"),"test.csv"); throw new Exception("negative price accepted"); } catch(InvalidDataException) { Check(true,"template rejects negative price"); }
try { MaterialUnitPriceImport.Read(Encoding.UTF8.GetBytes(unitHeader+"A,材料,,KG,1,2026-1-1,\nA,材料,,KG,2,2026-2-1,\n"),"test.csv"); throw new Exception("overlap accepted"); } catch(InvalidDataException) { Check(true,"template rejects overlapping periods"); }
if(args.Length>1 && args[0]=="--unit-price") { var actual=MaterialUnitPriceImport.Read(File.ReadAllBytes(args[1]),args[1]); Check(actual.Count>0,"actual GBK price file parses"); Console.WriteLine($"Template rows={actual.Count}"); }

var duplicateUnit=MaterialUnitPriceImport.Read(Encoding.UTF8.GetBytes(unitHeader+"A,材料,,KG,0.168141593,2026-1-1,\nA,材料,,KG,0.168141593,2026-1-1,\n"),"test.csv");
Check(duplicateUnit.Count==1 && duplicateUnit[0].CostPrice==0.168142m,"template merges exact duplicates and rounds six decimals");
try { MaterialUnitPriceImport.Read(Encoding.UTF8.GetBytes(unitHeader+"A,材料,,KG,1,2026-2-1,2026-1-1\n"),"test.csv"); throw new Exception("invalid expiry accepted"); } catch(InvalidDataException) { Check(true,"template rejects reversed dates"); }

var priorUnit=new MaterialUnitPrice("A","材料","","KG",1,new DateTime(2026,1,1),null,2);
var laterUnit=priorUnit with {CostPrice=2,EffectiveFrom=new DateTime(2026,3,1),SourceRow=3};
var appendPlan=MaterialUnitPriceImport.Append([priorUnit],[laterUnit]);
Check(appendPlan.Count==2 && appendPlan[0].EffectiveTo==laterUnit.EffectiveFrom && appendPlan[1].CostPrice==2,"append retains old price and closes open period at new effective date");
Check(MaterialUnitPriceImport.Append(appendPlan,[priorUnit,laterUnit]).Count==2,"append repeated prices skips duplicates after automatic expiry");
try {MaterialUnitPriceImport.Append([priorUnit],[priorUnit with {CostPrice=3}]);throw new Exception("append conflict accepted");} catch(InvalidDataException){Check(true,"append rejects changed price on same effective date");}
try {MaterialUnitPriceImport.Append([priorUnit with {EffectiveTo=new DateTime(2026,4,1)}],[laterUnit]);throw new Exception("fixed expiry overlap accepted");} catch(InvalidDataException){Check(true,"append does not overwrite explicit expiry");}
Check(MaterialUnitPriceImport.Append([laterUnit],[priorUnit])[0].EffectiveTo==laterUnit.EffectiveFrom,"append earlier historical version ends at existing later version");
var appendFile=MaterialUnitPriceImport.Read(Encoding.UTF8.GetBytes(unitHeader+"A,材料,,KG,1,2026-1-1,\nA,材料,,KG,2,2026-3-1,\n"),"test.csv",true);
Check(MaterialUnitPriceImport.Append([],appendFile)[0].EffectiveTo==new DateTime(2026,3,1),"append accepts multiple new dated open prices");
