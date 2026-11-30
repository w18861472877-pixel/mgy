public static class MaterialPurchaseChecks
{
    public static void Run(Action<bool,string> check)
    {
        List<string> Row(string id="3401-0001",bool special=true) {
            var c=Enumerable.Repeat("",36).ToList();
            c[0]="000123";c[1]="测试材料";c[3]="验收";c[4]="2026-07-15";c[5]=id;c[6]="S1";c[8]="10";c[9]="kg";c[11]="RMB";c[12]="1";c[13]="11.30";c[14]="0";c[15]=special?"100":"113";c[17]="2026-07-01";c[22]="Y";c[23]=special?"13":"0";c[24]=c[15];c[25]=c[23];c[28]="113";c[29]="113";return c;
        }
        MaterialPurchaseInput Parse(params List<string>[] rows)=>MaterialPurchaseImport.FromRows(rows.Select((r,i)=>(i+2,r)));
        var result=Parse(Row());
        check(result.Errors.Count==0&&result.Rows[0].CostPrice==10&&result.Rows[0].InvoiceType=="专票","special invoice deducts actual tax");
        check(result.Rows[0].PartNo=="000123"&&result.Rows[0].Unit=="KG","identifiers preserved and units normalized");
        result=Parse(Row(special:false));
        check(result.Rows[0].CostPrice==11.3m&&result.Rows[0].InvoiceType=="普票","ordinary invoice retains full cost");
        check(Parse(Row(),Row()).DuplicateRows==1,"repeated receipt skipped");
        var other=Row();other[6]="S2";
        check(Parse(Row(),other).Errors.Count==1,"conflicting receipt blocks import");
        other=Row();other[8]="0";check(Parse(other).Errors.Count==1,"zero quantity rejected");
        other=Row();other[17]="";check(Parse(other).Errors.Count==1,"missing purchase date rejected");
        other=Row();other[25]="12";check(Parse(other).Errors.Count==1,"amount and tax reconciliation enforced");
        other=Row();other[3]="退货";check(Parse(other).SkippedRows==1,"returns do not reset purchase prices");
        other=Row();other[22]="N";check(Parse(other).SkippedRows==1,"unaudited receipts do not set prices");
        other=Row();other[13]="11";check(Parse(other).Errors.Count==1,"unexplained price discrepancy rejected");
        other=Row();other[14]="2";check(Parse(other).Errors.Count==1,"nonzero fees require explicit treatment");
        other=Row();other[15]="100.01";other[23]="12.99";other[24]=other[15];other[25]=other[23];
        check(Parse(other).Rows[0].CostPrice==10.001m,"actual amount precision survives displayed-price rounding");
    }
}
