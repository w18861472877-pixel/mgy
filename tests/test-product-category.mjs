import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
const root=path.resolve(import.meta.dirname,'..'), work=path.resolve(root,'../.build/product-category-test');
fs.mkdirSync(work,{recursive:true});
const source=fs.readFileSync(path.join(root,'backend/Program.cs'),'utf8');
const names=['DecodeCsvBytes','NormalizeTrailingEmptyCsvColumns','NormalizeCsvColumnName','CsvCell','ParseCsvLine','ParseCsvRecords','DimProductImportColumns','LegacyDimProductImportColumns','DecodeLooseCsvCell','IsDimProductPriceCell','IsLooseCsvFieldComplete','IsDimProductRecordStart','ParseLooseCurrentDimProductRow','ParseLooseCurrentDimProductRecords','ParseLooseLegacyDimProductRecords','NormalizeDimProductCsvForImport'];
const blocks=source.split(/(?=^static )/m);
const helpers=names.map(n=>blocks.find(b=>new RegExp('^static [^\\n]*\\b'+n+'\\(').test(b)).split(/\n(?=app\.|\/\/ =)/)[0]).join('\n');
fs.writeFileSync(work+'/Test.csproj','<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>');
fs.writeFileSync(work+'/Program.cs',String.raw`using System.Text;
using System.Globalization;
using System.Text.RegularExpressions;
void Check(bool ok,string label){if(!ok)throw new Exception(label);}
var six="SKU,SKU2,品号,中文名,产品类别,品类\n";
var five="SKU,SKU2,品号,中文名,产品类别\n";
var seven="SKU,SKU2,品号,中文名,未税单价,易飞含税价,产品类别\n";
foreach(var (csv,name,category,rows) in new (string,string,string,int)[]{
(six+"A,A,001,横梁,铁制连接件,横梁\n","横梁","横梁",1),
(six+"A,A,001,\"手机,支架\",铁制连接件,\"手机,支架\"\n","手机,支架","手机,支架",1),
(six+"A,A,001,Ford, GMC 2\" 挂钩,铁制连接件,手机支架\nB,B,,旧产品,铁制连接件,\n","Ford, GMC 2\" 挂钩","手机支架",2),
(six+"A,A,001,\"多行\n中文名\",铁制连接件,横梁\n","多行\n中文名","横梁",1),
(six+"A,A,001,Ford 2\" 挂钩,铁制连接件,\"其他,QT\"\n","Ford 2\" 挂钩","其他,QT",1),
(five+"A,A,001,横梁,铁制连接件\n","横梁","",1),
(five+"A,A,001,Ford, GMC 2\" 挂钩,铁制连接件\nB,B,,旧产品,铁制连接件\n","Ford, GMC 2\" 挂钩","",2),
(seven+"A,A,001,Ford, GMC 2\" 挂钩,10,11,铁制连接件\n","Ford, GMC 2\" 挂钩","",1)}) {
var actual=ParseCsvRecords(NormalizeDimProductCsvForImport(csv,out _)).ToList();
Check(actual.Count==rows+1 && actual.All(r=>r.Count==6),"row count/6 columns");
Check(actual[1][3]==name && actual[1][5]==category,"name/category preserved: "+csv+" => "+string.Join(" | ",actual[1]));
}
try { NormalizeDimProductCsvForImport(six+"A,A,001,不完整,铁制连接件",out _);throw new Exception("bad row accepted"); }catch(InvalidDataException){}
Console.WriteLine("Passed: new 6-column, quoted category, WPS recovery, multiline, empty item code/category, old 5/7-column, invalid row rejection");
if(args.Length==2){
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var decoded=DecodeCsvBytes(File.ReadAllBytes(args[0]));
var csv=NormalizeTrailingEmptyCsvColumns(decoded,out _);
var normalized=NormalizeDimProductCsvForImport(csv,out _);
var records=ParseCsvRecords(normalized).ToList();
Check(records.All(r=>r.Count==6),"real file column count");
File.WriteAllText(args[1],normalized,new UTF8Encoding(false));
Console.WriteLine($"Actual source file: {records.Count-1} records, {records.Skip(1).Count(r=>!string.IsNullOrWhiteSpace(r[5]))} with 品类");
}
`+helpers);
execFileSync('D:/mgy/.dotnet/dotnet.exe',['run','--project',work+'/Test.csproj','--',...process.argv.slice(2)],{stdio:'inherit'});
