import fs from 'node:fs'
const source = fs.readFileSync('backend/Program.cs', 'utf8')
const path = 'D:/mgy/.build/detail-batch-test'
const methods = ['QuoteIdent','DecodeCsvBytes','ParseCsvLine','ImportUnmatchedException','GetWarehouseFreeAgingItemMasterGapAsync','ValidateImportedTableAsync','CreateImportBackupAsync','TableCnName']
const definitions = source.split(/(?=^static )/m)
const helpers = methods.map(name => {
  const block = definitions.find(block => new RegExp('^static [^\\n]*\\b' + name + '\\(').test(block))
  if (!block) throw Error(name)
  return block.split(/\n(?=app\.|\/\/ =)/)[0].trim()
}).join('\n')
const records = ['ImportBackupInfo','ProductPriceOverlapRow','StandardCostOverlapRow','SemiFinishedCostBalanceRow','StandardCostBalanceRow'].map(name => source.match(new RegExp('record '+name+'\\([\\s\\S]*?\\);'))[0]).join('\n')
const endpoints = source.slice(source.indexOf('app.MapGet("/api/detail/batch-export"'), source.indexOf('app.MapGet("/api/detail/import-template"'))
const preamble = `using System.Text;\nusing System.Text.Json;\nusing System.Text.RegularExpressions;\nusing System.Security.Cryptography;\nusing System.IO.Compression;\nusing System.Security.Claims;\nusing Dapper;\nusing Npgsql;\nvar builder = WebApplication.CreateBuilder(args);\nbuilder.WebHost.UseUrls("http://127.0.0.1:55440");\nvar app=builder.Build();\nEncoding.RegisterProvider(CodePagesEncodingProvider.Instance);\napp.Use(async (ctx,next)=> { if(ctx.Request.Headers["X-Test-Admin"]=="yes") ctx.User=new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim(ClaimTypes.Name,"batch-test"),new Claim(ClaimTypes.Role,"admin")},"test")); await next(); });\nNpgsqlConnection Db()=>new("Host=127.0.0.1;Port=55439;Database=postgres;Username=postgres");\n`
fs.writeFileSync(path+'/Program.cs',preamble+endpoints+'\napp.Run();\n'+helpers+'\n'+records)
fs.writeFileSync(path+'/BatchTest.csproj',`<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><Reference Include="Dapper"><HintPath>../detail-batch-check/Dapper.dll</HintPath></Reference><Reference Include="Npgsql"><HintPath>../detail-batch-check/Npgsql.dll</HintPath></Reference></ItemGroup></Project>`)
fs.copyFileSync('backend/ItemMasterImport.cs',path+'/ItemMasterImport.cs')
console.log('Generated test harness using unchanged production handlers and validators')
