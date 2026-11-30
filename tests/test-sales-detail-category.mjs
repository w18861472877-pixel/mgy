import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
const root=path.resolve(import.meta.dirname,'..');
const work=path.resolve(root,'../.build/sales-detail-category-test');
fs.mkdirSync(work,{recursive:true});
const source=fs.readFileSync(path.join(root,'backend/Program.cs'),'utf8');
const fragment=source.match(/            \{priceCte\},\r?\n            product AS \([\s\S]*?ORDER BY ABS\(a\.variance_amount\) DESC, ABS\(a\.revenue\) DESC;/)?.[0];
if(!fragment)throw new Error('Sales analysis detail query missing');
const blocks=source.split(/(?=^static )/m);
const helpers=['QuoteIdent','YmExpr','SalesOrderDateSql','SkuPriceImpactCte'].map(name=>{
  const block=blocks.find(b=>new RegExp('^static [^\\n]*\\b'+name+'\\(').test(b));
  if(!block)throw new Error('Missing SQL helper: '+name);
  return block.split(/\n(?=app\.|\/\/ =)/)[0];
}).join('\n');
fs.writeFileSync(work+'/Test.csproj','<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>');
fs.writeFileSync(work+'/Program.cs',`var priceCte=SkuPriceImpactCte("1=1");\nFile.WriteAllText(args[0],$@"${fragment}");\n`+helpers);
execFileSync(path.resolve(root,'../.dotnet/dotnet.exe'),['run','--project',work+'/Test.csproj','--',work+'/query.sql'],{stdio:'inherit'});
const query=fs.readFileSync(work+'/query.sql','utf8');
const fixtureCte=`WITH sales_priced AS (SELECT * FROM (VALUES
('EXACT','EX1','EXACT',3.0,300.0,100.0,'成品销售价格历史'),
('EXACT','EX1','EXACT',-1.0,-100.0,100.0,'成品销售价格历史'),
('UNIQUE','NO-EXACT','UNIQUE',2.0,200.0,100.0,'成品销售价格历史'),
('CONFLICT','NO-EXACT','CONFLICT',1.0,100.0,100.0,'成品销售价格历史'),
('BLANK','B1','BLANK',1.0,100.0,100.0,'成品销售价格历史'),
('MISSING','NO-EXACT','MISSING',1.0,100.0,100.0,'成品销售价格历史'),
('MIXED','M1','MIXED',1.0,100.0,100.0,'成品销售价格历史'),
('MIXED','M2','MIXED',1.0,100.0,100.0,'成品销售价格历史'),
('RAW','RAW',NULL,1.0,100.0,100.0,'成品销售价格历史')
) f(sku,sales_sku,sales_sku2,qty,revenue,current_price,baseline_source))`;
const fixtureQuery=fragment.replace('{priceCte}',()=>fixtureCte).replaceAll('""','"');
fs.writeFileSync(work+'/test.sql',String.raw`\set ON_ERROR_STOP on
BEGIN;
CREATE TEMP TABLE actual AS `+query+String.raw`
DO $$ BEGIN
 IF (SELECT SUM("RowCount") FROM actual)<>(SELECT COUNT(*) FROM public.vw_sales_profit_base) THEN RAISE EXCEPTION 'sales row count changed'; END IF;
 IF ABS((SELECT SUM("Revenue") FROM actual)-(SELECT SUM("有效销售收入") FROM public.vw_sales_profit_base))>0.01 THEN RAISE EXCEPTION 'revenue changed'; END IF;
 IF ABS((SELECT SUM("Qty") FROM actual)-(SELECT SUM("数量") FROM public.vw_sales_profit_base))>0.000001 THEN RAISE EXCEPTION 'quantity changed'; END IF;
 IF (SELECT COUNT(*) FROM actual)<>(SELECT COUNT(DISTINCT "Sku") FROM actual) THEN RAISE EXCEPTION 'SKU aggregation duplicated'; END IF;
 IF EXISTS(SELECT 1 FROM actual WHERE "FinishedCategory" IS NULL OR "FinishedCategory"='') THEN RAISE EXCEPTION 'category missing'; END IF;
END $$;
SELECT COUNT(*) AS sku_rows,COUNT(DISTINCT "FinishedCategory") AS categories,SUM("RowCount") AS sales_rows FROM actual;
CREATE TEMP TABLE dim_product("SKU" text PRIMARY KEY,"SKU2" text,"中文名" text,"产品类别" text,"品类" text);
INSERT INTO dim_product VALUES
('EX1','EXACT','支架','铁制连接件',' 手机支架 '),('EX2','EXACT','其他','铁制连接件','其他'),
('U1','UNIQUE','横梁','铁制连接件','横梁'),('U2','UNIQUE','横梁','铁制连接件','横梁'),
('C1','CONFLICT','冲突1','铁制连接件','挂钩'),('C2','CONFLICT','冲突2','铁制连接件','横梁'),
('B1','BLANK','空品类','其他',' '),('B2','BLANK','另一产品','其他','挂钩'),
('M1','MIXED','混合1','铁制连接件','挂钩'),('M2','MIXED','混合2','铁制连接件','横梁'),
('RAW',NULL,'无SKU2','其他','无SKU2品类');
CREATE TEMP TABLE fixture AS `+fixtureQuery+String.raw`
DO $$ BEGIN
 IF (SELECT "FinishedCategory" FROM fixture WHERE "Sku"='EXACT')<>'手机支架' THEN RAISE EXCEPTION 'exact SKU priority failed'; END IF;
 IF (SELECT "FinishedCategory" FROM fixture WHERE "Sku"='UNIQUE')<>'横梁' THEN RAISE EXCEPTION 'unique SKU2 fallback failed'; END IF;
 IF (SELECT "FinishedCategory" FROM fixture WHERE "Sku"='CONFLICT')<>'品类冲突' THEN RAISE EXCEPTION 'ambiguous fallback failed'; END IF;
 IF (SELECT "FinishedCategory" FROM fixture WHERE "Sku"='BLANK')<>'未分类' THEN RAISE EXCEPTION 'blank exact category incorrectly fell back'; END IF;
 IF (SELECT "FinishedCategory" FROM fixture WHERE "Sku"='MISSING')<>'未分类' THEN RAISE EXCEPTION 'missing product dropped'; END IF;
 IF (SELECT "FinishedCategory" FROM fixture WHERE "Sku"='MIXED')<>'品类冲突' THEN RAISE EXCEPTION 'mixed SKU2 categories incorrectly selected'; END IF;
 IF (SELECT "FinishedCategory" FROM fixture WHERE "Sku"='RAW')<>'无SKU2品类' THEN RAISE EXCEPTION 'raw SKU exact match failed'; END IF;
 IF (SELECT "Qty" FROM fixture WHERE "Sku"='EXACT')<>2 OR (SELECT "Revenue" FROM fixture WHERE "Sku"='EXACT')<>200 THEN RAISE EXCEPTION 'signed returns changed'; END IF;
 IF (SELECT COUNT(*) FROM fixture)<>7 OR (SELECT SUM("RowCount") FROM fixture)<>9 OR (SELECT SUM("Revenue") FROM fixture)<>1000 THEN RAISE EXCEPTION 'join multiplied totals'; END IF;
END $$;
SELECT 'PASS: actual sales totals, exact SKU, unique SKU2, conflicts, blank/missing categories, signed returns' AS test;
ROLLBACK;
`);
execFileSync('D:/pg/pgsql/bin/psql.exe',['-X','-h',process.env.PGHOST||'127.0.0.1','-p',process.env.PGPORT||'5433','-U',process.env.PGUSER||'postgres','-d',process.env.PGDATABASE||'postgres','-v','ON_ERROR_STOP=1','-f',work+'/test.sql'],{stdio:'inherit',env:{...process.env,PGCLIENTENCODING:'UTF8'}});
