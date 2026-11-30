import assert from 'node:assert/strict'
import {buildCostResultView} from '../../frontend/src/bomCostView.js'
const bom=[
 {sourceRow:1,partNo:'ROOT',name:'主件',level:0,parent:null,attribute:'自制件',quantity:0,unit:'个'},
 {sourceRow:2,partNo:'A',name:'半成品',level:1,parent:0,attribute:'自制件',quantity:2,unit:'个'},
 {sourceRow:3,partNo:'M',name:'材料',level:2,parent:1,attribute:'采购件',quantity:3,unit:'KG'},
 {sourceRow:4,partNo:'M',name:'重复材料',level:1,parent:0,attribute:'采购件',quantity:1,unit:'KG'}]
const cost={categories:[{name:'材料成本',amount:null,knownAmount:4},{name:'机加人工',amount:2,knownAmount:2},{name:'包装人工',amount:1,knownAmount:1},{name:'委外加工',amount:3,knownAmount:3}],lines:[
 {sourceRow:2,partNo:'A',category:'机加人工',amount:2},
 {sourceRow:2,partNo:'A',category:'包装人工',amount:1},
 {sourceRow:2,partNo:'A',category:'委外加工',amount:3},
 {sourceRow:3,partNo:'M',category:'材料成本',amount:4},
 {sourceRow:4,partNo:'M',category:'材料成本',amount:null}],issues:[{row:4,partNo:'M',category:'材料成本',message:'missing'}]}
const before=JSON.stringify({cost,bom})
const view=buildCostResultView(cost,bom)
assert.equal(view.rows[0].aggregateTotal,10,'incomplete root still displays all known costs')
assert.deepEqual(view.rows[0].aggregateCells.map(x=>x.knownAmount),[4,3,3],'root groups match category known totals')
assert.equal(view.rows[1].aggregateTotal,10,'subassembly includes its own labor/outsource and child materials')
assert.equal(view.rows[2].aggregateTotal,4,'leaf cost is not double counted')
assert.equal(view.rows[3].aggregateTotal,0,'unknown row contributes no fabricated cost')
assert.equal(view.rows[0].pendingCount,1)
assert.equal(view.rows[0].subtreeComplete,false)
assert.equal(view.rows[1].subtreeComplete,true,'sibling missing price does not block complete branch')
assert.equal(view.rows[2].unit,'KG')
assert.equal(view.rows[0].childCount,2)
assert.equal(JSON.stringify({cost,bom}),before,'aggregation does not mutate costs or BOM')
const tiny={...cost,lines:[{sourceRow:3,partNo:'M',category:'材料成本',amount:0.0000004},{sourceRow:4,partNo:'M',category:'材料成本',amount:0.0000004}],issues:[]}
assert.equal(buildCostResultView(tiny,bom).rows[0].aggregateTotal,0.000001,'round after branch aggregation to retain small contributions')
console.log('12 hierarchy/partial cost view checks passed')

assert.equal(view.rows[1].unitTotal,5,'quantity-two subassembly exposes single cost rather than cumulative ten')
assert.equal(view.rows[1].compositionCost,10,'composition cost separately multiplies single cost by local quantity')
assert.equal(view.rows[2].unitTotal,0.666667,'material row exposes cost per one material unit, removing all ancestor quantities')
assert.equal(view.rows[2].compositionCost,2,'composition cost uses local quantity and unrounded single cost')
assert.equal(view.rows[1].lines[0].singleAmount,1,'labor detail amount is per one subassembly')
assert.equal(view.rows[1].lines[0].compositionCost,2,'labor detail separates composition cost')
const lossBom=bom.map(row=>({...row,lossPercent:0}));lossBom[1].lossPercent=20;lossBom[2].lossPercent=10
const lossCost={...cost,lines:[{sourceRow:2,partNo:'A',category:'委外加工',quantity:2.4,amount:24},{sourceRow:3,partNo:'M',category:'委外加工',quantity:7.92,amount:79.2}],issues:[]}
const lossView=buildCostResultView(lossCost,lossBom)
assert.equal(lossView.rows[1].unitTotal,43,'single subassembly removes ancestor/own outsourced loss while retaining child loss')
assert.equal(lossView.rows[2].unitTotal,10,'single child cost is independent of upstream usage and losses')
const zeroBom=bom.map(row=>({...row}));zeroBom[1].quantity=0
assert.equal(buildCostResultView({...cost,lines:[],issues:[]},zeroBom).rows[1].unitTotal,null,'unpriced zero usage cannot fabricate single cost by dividing zero')
console.log('9 single/composition cost checks passed')
