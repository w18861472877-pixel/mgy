import assert from 'node:assert/strict'
import fs from 'node:fs'
const base='http://127.0.0.1:5080/api'
const sessions=[]
let checks=0
function check(condition,label){assert.ok(condition,label);checks++;console.log('PASS',label)}
async function login(key){
 const r=await fetch(base+'/auth/login',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({username:process.env[key],password:process.env.FINANCE_TEST_PASSWORD})})
 assert.equal(r.status,200)
 const pairs=r.headers.getSetCookie().map(x=>x.split(';')[0])
 const csrf=pairs.find(x=>x.startsWith('finance_csrf='))
 const session={Cookie:pairs.join('; '),'X-CSRF-Token':decodeURIComponent(csrf.slice(13))}
 sessions.push(session);return session
}
async function call(url,headers={},body){
 const r=await fetch(base+url,{method:body?'POST':'GET',headers,body,signal:AbortSignal.timeout(180000)})
 const text=await r.text();let data;try{data=JSON.parse(text)}catch{data={message:text.slice(0,1000)}}return {status:r.status,data}
}
const bytes=fs.readFileSync(process.env.MATERIAL_PURCHASE_FILE)
function form(confirm=false){const data=new FormData();data.append('file',new Blob([bytes]),'材料进货明细.xls');data.append('confirm',String(confirm));return data}
try{
 check((await call('/bom/material-prices')).status===401,'prices require authentication')
 const account=await login('FINANCE_TEST_USER')
 const restricted=await login('FINANCE_SUMMARY_TEST_USER')
 const readonly=await login('FINANCE_READONLY_TEST_USER')
 check((await call('/bom/material-prices',restricted)).status===403,'restricted data scope cannot read material prices')
 check((await call('/bom/material-purchases/import',restricted,form())).status===403,'restricted data scope cannot import prices')
 check((await call('/bom/material-purchases/import',readonly,form())).status===403,'read-only role cannot import prices')
 check((await call('/bom/material-purchases/import',{Cookie:account.Cookie},form())).status===403,'import requires CSRF protection')
 const before=await call('/bom/material-prices?history=true',account)
 assert.equal(before.status,200,JSON.stringify(before.data))
 const preview=await call('/bom/material-purchases/import',account,form())
 assert.equal(preview.status,200,JSON.stringify(preview.data))
 assert.ok(preview.data.ok,JSON.stringify(preview.data))
 check(preview.data.requiresConfirmation&&preview.data.inputRows===3218&&preview.data.parts===828,'workbook preflight validates 3218 receipts and 828 parts')
 check(preview.data.specialInvoices===3087&&preview.data.ordinaryInvoices===131,'invoice classification follows confirmed ERP rule')
 const afterPreview=await call('/bom/material-prices?history=true',account)
 check(afterPreview.data.total===before.data.total,'preflight rollback preserves stored price history')
 let committed
 if(process.env.MATERIAL_PURCHASE_IMPORT==='YES'){
  committed=await call('/bom/material-purchases/import',account,form(true))
  assert.equal(committed.status,200,JSON.stringify(committed.data))
  check(committed.data.ok&&!committed.data.requiresConfirmation,'confirmed source workbook imported')
  const again=await call('/bom/material-purchases/import',account,form(true))
  check(again.data.ok&&again.data.newReceipts===0&&again.data.priceChanges===0&&again.data.duplicateRows===3218,'repeat upload is idempotent')
 }
 const current=await call('/bom/material-prices?search=1100010301',account)
 if(current.data.rows.length){
  check(current.data.rows.length===1&&current.data.rows[0].costPrice===3.353982&&current.data.rows[0].invoiceType==='专票','latest heat-plate cost uses net amount divided by quantity')
  const history=await call('/bom/material-prices?search=1100010301&history=true',account)
  check(history.data.total>1&&history.data.rows.every(x=>x.effectiveFrom),'price history retains purchase dates')
 }
 const bom=await call('/bom/versions?search=21C1296001',account)
 assert.ok(bom.data.rows.length)
 const id=bom.data.rows[0].id
 const cost=await call('/bom/versions/'+id+'/cost?date=2026-10-16',account)
 assert.equal(cost.status,200,JSON.stringify(cost.data))
 check(cost.data.taxBasis==='purchase','BOM uses fixed invoice-aware purchase cost basis')
 check(cost.data.lines.filter(x=>x.category==='材料成本'&&x.amount!==null).every(x=>x.source.includes('材料进货')),'material costs trace to receipts rather than quotation orders')
 if(current.data.rows.length)check(cost.data.lines.some(x=>x.partNo==='1100010301'&&x.unitPrice===3.353982),'BOM consumes imported current material price')
 const old=await call('/bom/versions/'+id+'/cost?date=2026-01-01',account)
 check(old.data.issues.some(x=>x.code==='MATERIAL_PRICE_MISSING'),'future receipts cannot supply historical costing')
 const obsolete=await call('/bom/versions/'+id+'/cost?date=2026-10-16&taxBasis=inclusive',account)
 check(obsolete.status===400,'obsolete quotation tax-basis requests rejected')
 fs.writeFileSync(process.env.MATERIAL_PURCHASE_REPORT,JSON.stringify({checks,preview:preview.data,committed:committed?.data,example:current.data.rows[0]},null,2))
 console.log(checks+' purchase API checks passed')
}finally{
 for(const s of sessions)await call('/auth/logout',s,new FormData())
}
