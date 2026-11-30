// Run after backend build. Optional arguments: source .xls and matching .xlsx fixture.
import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
const root=process.cwd(), work=path.resolve(root,'../.build/material-price-test');
fs.mkdirSync(work,{recursive:true});
const backend=path.resolve(root,'../.build/material-price-check');
const program=fs.readFileSync('backend/Program.cs','utf8');
const definitions=program.split(/(?=^static )/m);
const helpers=['ParseCsvRecords','DecodeCsvBytes'].map(n=>definitions.find(b=>new RegExp('^static [^\\n]*\\b'+n+'\\(').test(b)).split(/\n(?=app\.|\/\/ =)/)[0]).join('\n');
fs.writeFileSync(work+'/Test.csproj',`<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><Compile Include="${root.replaceAll('\\','/')}/backend/MaterialPriceImport.cs" Link="MaterialPriceImport.cs"/><Reference Include="ExcelDataReader"><HintPath>${backend.replaceAll('\\','/')}/ExcelDataReader.dll</HintPath></Reference></ItemGroup></Project>`);
fs.writeFileSync(work+'/Program.cs',`using System.Text;
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var row = new string[35]; Array.Fill(row, "");
foreach(var (index,value) in new (int,string)[]{(0,"3201"),(1,"00123"),(2,"20260929"),(3,"SUP01"),(4,"RMB"),(7,"Y"),(17,"3201"),(18,"00123"),(19,"0001"),(20,"MAT01"),(21,"材料,测试"),(25,"只"),(26,"23"),(30,"20260901")}) row[index]=value;
string ConvertRow(string[] r)=>MaterialPriceImport.FromRows(new[]{(1,MaterialPriceImport.SourceHeaders.ToList()),(2,r.ToList())});
void Check(bool ok,string message){if(!ok)throw new Exception(message);}
void Reject(Action action,string name){try{action();}catch(InvalidDataException){Console.WriteLine("Rejected: "+name);return;}throw new Exception("Expected rejection: "+name);}
var csv=ConvertRow(row);
var outputPath=Environment.GetEnvironmentVariable("MATERIAL_PRICE_TEST_CSV");
if(!string.IsNullOrEmpty(outputPath)) File.WriteAllText(outputPath,csv,new UTF8Encoding(false));
Check(!csv.Replace("\\r\\n", "").Contains('\\n'), "CSV record endings must be CRLF on Windows and Linux");
var cells=ParseCsvRecords(csv).ToList();
Check(cells[1][19]=="0001" && cells[1][2]=="2026-09-29" && cells[1][30]=="2026-09-01", "dates/identifiers");
Check(cells[0][7]=="单头含税" && cells[0][29]=="明细含税" && cells[1][29]=="", "duplicate headers and null tax");
Check(MaterialPriceImport.FromRows(cells.Select((r,i)=>(i+1,r)))==csv,"canonical CSV round trip");
var multiline=(string[])row.Clone();multiline[21]="材料\\n换行测试";
Check(ParseCsvRecords(ConvertRow(multiline)).ToList()[1][21]==multiline[21],"quoted embedded newline round trip");
var smallPrice=(string[])row.Clone();smallPrice[26]="1E-06";
Check(ParseCsvRecords(ConvertRow(smallPrice)).ToList()[1][26]=="0.000001","Excel numeric scientific notation preserves six decimals");
foreach(var encoding in new[]{Encoding.UTF8,Encoding.GetEncoding("GB18030")})
Check(MaterialPriceImport.FromRows(ParseCsvRecords(DecodeCsvBytes(encoding.GetBytes(csv))).Select((r,i)=>(i+1,r)))==csv,"encoding roundtrip");
foreach(var (index,value) in new (int,string)[]{(18,"mismatch"),(26,"-1"),(26,"0.0000001"),(2,"20260230"),(31,"20260801"),(20,"")}){var bad=(string[])row.Clone();bad[index]=value;Reject(()=>ConvertRow(bad),index+":"+value);}
Reject(()=>MaterialPriceImport.FromRows(new[]{(1,MaterialPriceImport.SourceHeaders.ToList()),(2,row.ToList()),(3,row.ToList())}),"duplicate key");
Reject(()=>MaterialPriceImport.FromWorkbook(Encoding.UTF8.GetBytes("not excel")),"invalid workbook");
if(args.Length>=1){
 var xls=MaterialPriceImport.FromWorkbook(File.ReadAllBytes(args[0]));
 if(args.Length==2){
  var xlsx=MaterialPriceImport.FromWorkbook(File.ReadAllBytes(args[1]));
  Check(xls==xlsx,"XLS/XLSX differ (fixtures must represent the same source revision)");
 }
 var records=ParseCsvRecords(xls).ToList();
 Check(records.Count==149 && records.All(r=>r.Count==35),"source record count/columns");
 if(args.Length==2) Check(records[1][19]=="0001" && records[148][19]=="0148","original source sequences");
 File.WriteAllText("${work.replaceAll('\\','/')}/actual.csv",xls,new UTF8Encoding(false));
 Console.WriteLine("Source workbook: 148 records, 35 columns; optional matching XLSX verified");
}
Console.WriteLine("Material price importer checks passed");
${helpers}`);
execFileSync('D:/mgy/.dotnet/dotnet.exe',['run','--project',work+'/Test.csproj','--',...process.argv.slice(2)],{stdio:'inherit'});
