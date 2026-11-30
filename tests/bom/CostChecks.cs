public static class BomCostChecks
{
    public static void Run(Action<bool, string> check)
    {
        var date = new DateOnly(2026, 10, 16);
        BomLine Node(int row, int level, int? parent, string part, string attr, decimal qty = 1, decimal basis = 1, decimal loss = 0) => new(row, level, parent, part, part, attr, "", "个", qty, basis, loss);
        BomMaterialPrice Price(string part, decimal amount = 10) => new(part,"个",amount,"2026-01-01","","T-1-1","S","专票",amount*1.13m,"test.xls",2);
        BomLaborRate Rate(string process, string category = "机加人工") => new(process,process,category,"元/小时",20,"2026-01-01","");
        BomCostResult Calc(List<BomLine> nodes, BomCostData data, string tax = "purchase") => BomCostCalculator.Calculate(nodes,data,date,tax);
        decimal? Cost(BomCostResult result, string name) => result.Categories.Single(x=>x.Name==name).Amount;
        var root = Node(2,0,null,"P","自制件",0,0,30);
        var child = Node(3,1,0,"M","采购件",2,4,10);
        BomCostData Data() => new() {
            Materials = [Price("M")],
            Hours = [new("P","加工",0.5m),new("P","包装",0.25m)],
            Rates = [Rate("加工"),Rate("包装","包装人工")],
            Routes = [new("P","加工","加工","厂内"),new("P","包装","包装","厂内"),new("P","O","委外","委外")],
            Outsourcing = [new("O","委外","S","","按重量","KG",3,"2026-01-01","","V1","启用")],
            Weights = [new("P","P",2,"KG","启用")]
        };
        var result = Calc([root,child],Data());
        var templateData=Data(); templateData.Materials=[Price("M") with {InvoiceType="模板单价",Supplier="",ReceiptNo=""}];
        check(Calc([root,child],templateData).Total==26.5m,"template price costs directly without supplier or tax inference");
        check(result.Complete && result.Total == 26.5m,"four categories sum: material 5.5 + machining 10 + packaging 5 + outsourcing 6");
        check(Cost(result,"委外加工") == 6,"root usage/base/loss does not multiply own outsource");
        check(Cost(Calc([root,child with {Quantity=4}],Data()),"材料成本") == 44,"legacy equal usage/base deliberately does not divide base");
        var nested = new List<BomLine>{root,Node(3,1,0,"A","自制件",3,7,20),child with {SourceRow=4,Level=2,Parent=1}};
        var d = Data(); d.Hours.Add(new("A","加工",0.5m)); d.Routes.Add(new("A","加工","加工","厂内")); d.Routes.Add(new("A","O","委外","委外")); d.Weights.Add(new("A","A",1,"KG","启用"));
        result=Calc(nested,d);
        check(Cost(result,"材料成本")==16.5m,"legacy material ignores ancestor loss and base");
        check(Cost(result,"机加人工")==40 && Cost(result,"委外加工")==16.8m,"nested labor uses usage and outsourcing uses ancestor loss");
        check(Cost(Calc([root,child,child with {SourceRow=4}],Data()),"材料成本")==11,"repeated BOM lines each contribute");
        d=Data();d.Materials.Clear(); result=Calc([root,child],d);
        check(!result.Complete && result.Total is null && Cost(result,"材料成本") is null && Cost(result,"包装人工")==5,"missing price leaves unknown total and preserves known categories");
        d=Data();d.Materials.Add(Price("M") with {Supplier="S2"});result=Calc([root,child],d);
        check(result.Issues.Any(x=>x.Code=="MATERIAL_PRICE_AMBIGUOUS") && result.Lines.Single(x=>x.Category=="材料成本").Amount is null,"multiple suppliers never picked arbitrarily");
        d=Data();d.Materials[0]=Price("M") with {EffectiveFrom=""};
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="MATERIAL_DATE"),"empty material date remains incomplete");
        d=Data();d.Materials[0]=Price("M") with {EffectiveTo="2026-10-16"};
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="MATERIAL_PRICE_MISSING"),"price expiry is exclusive");
        d.Materials[0]=Price("M") with {EffectiveFrom="2026-10-16"};
        check(Calc([root,child],d).Complete,"price start date is inclusive");
        d=Data();d.Materials[0]=Price("M") with {InvoiceType=""};
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="MATERIAL_TAX_MISSING"),"unconfirmed invoice treatment blocks costing");
        d=Data();d.Materials[0]=Price("M") with {Unit="只"};result=Calc([root,child],d);
        check(result.Issues.Any(x=>x.Code=="MATERIAL_UNIT"),"purchase unit must match BOM");
        d=Data();d.Materials[0]=Price("M") with {InvoiceType="普票"};
        check(Cost(Calc([root,child],d),"材料成本")==5.5m,"ordinary invoice uses confirmed full cost without another tax deduction");
        d=Data();d.Rates[0]=Rate("加工") with {EffectiveFrom=""};
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="LABOR_RATE_DATE"),"undated labor rate cannot become zero or inferred date");
        d=Data();d.Hours.RemoveAt(1);result=Calc([root,child],d);
        check(Cost(result,"包装人工") is null && result.Issues.Any(x=>x.Code=="LABOR_HOURS"),"packaging route without hours is incomplete");
        d=Data();d.Hours.Add(new("P","加工",0.7m));
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="LABOR_HOURS"),"conflicting hours never averaged or summed");
        d=Data();d.Hours.Add(new("P","加工",0.5m));
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="LABOR_HOURS"),"identical duplicate hours must be confirmed rather than changing legacy sum");
        d=Data();d.Rates.Add(Rate("加工","包装人工") with {EffectiveFrom="2025-01-01",EffectiveTo="2026-01-01"});
        check(Cost(Calc([root,child],d),"机加人工")==10,"historical labor category does not override the unique active category");
        d=Data();d.Routes.RemoveAll(x=>x.Type=="厂内");
        check(Cost(Calc([root,child],d),"机加人工")==0,"hours outside inhouse route cannot charge labor");
        check(!Calc([root,child],d).Lines.Any(x=>x.Category is "机加人工" or "包装人工" or "人工待分类"),"no factory route means no labor detail even with hours");
        d=Data(); d.Hours.Add(new("P","路线外工序",100)); d.Rates.Add(Rate("路线外工序") with {Price=999});
        check(Cost(Calc([root,child],d),"机加人工")==10,"unrelated expensive orphan hours do not inflate route labor");
        d=Data();d.Rates.Add(Rate("加工") with {ProcessCode="OTHER",Price=999});
        check(Cost(Calc([root,child],d),"机加人工")==10,"same-name rate for another route code cannot charge or block matching labor");
        d=Data();d.Rates[0]=Rate("加工") with {ProcessCode="OTHER"};
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="LABOR_RATE_MATCH"),"route requires matching code as well as process name");
        d=Data();d.Hours[0]=new("P","工时表不同名称",0.1235m,"加工");
        check(Cost(Calc([root,child],d),"机加人工")==2.47m,"coded hours match route code even when hours process name differs");
        d.Hours.Add(new("P","加工",99));
        check(Cost(Calc([root,child],d),"机加人工")==2.47m,"coded hours take priority over historical name-only hours without double counting");
        d=Data();d.Hours[0]=new("P","加工",0.5m,"WRONG");
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="LABOR_HOURS"),"incorrect nonempty hours code cannot match by name");
        d=Data();d.Hours[0]=new("P","加工",0.5m,"加工");d.Hours.Add(new("P","不同名称",0.6m,"加工"));
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="LABOR_HOURS"),"duplicate hours for a process code remain incomplete");
        d=Data();d.Routes.Add(new("P","OTHER","加工","厂内"));
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="LABOR_PROCESS_CONFLICT"),"same-name multiple route codes remain ambiguous");
        d=Data();d.Routes.Add(d.Routes[0]);
        check(Cost(Calc([root,child],d),"机加人工")==10,"identical route duplicates do not duplicate labor");
        d=Data();d.Outsourcing.Add(d.Outsourcing[0] with {Supplier="S2"});
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="OUTSOURCE_PRICE_MATCH"),"outsourcing supplier ambiguity blocks amount");
        d=Data();d.Outsourcing.Add(d.Outsourcing[0] with {Name="P",Method="按件",Unit="个",Price=8});
        check(Cost(Calc([root,child],d),"委外加工")==8,"specific per-piece price preferred within same supplier");
        d.Outsourcing.Add(d.Outsourcing[0] with {Supplier="S2"});
        check(Cost(Calc([root,child],d),"委外加工") is null,"specific quote never erases a competing supplier");
        d=Data();d.Weights.Add(new("","P",9,"KG","启用"));
        check(Cost(Calc([root,child],d),"委外加工")==6,"weight exact part precedes name fallback");
        d=Data();d.Weights.Clear();
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="OUTSOURCE_WEIGHT"),"missing weight leaves amount unknown");
        d=Data();d.Outsourcing[0]=d.Outsourcing[0] with {Method="按面积"};
        check(Calc([root,child],d).Issues.Any(x=>x.Code=="OUTSOURCE_METHOD"),"unsupported pricing cannot silently cost zero");
        d=Data();d.Materials[0]=Price("M",0);
        check(Cost(Calc([root,child],d),"材料成本")==0,"explicit confirmed zero price is distinguishable from missing");
        d=Data();d.Materials.Clear();
        check(Calc([root,child with {Quantity=0}],d).Complete,"zero-quantity contribution requires no fabricated price");
        check(!Calc([root,child with {Attribute="配置件"}],Data()).Complete,"unknown attribute cannot report complete zero cost");
        d=Data();d.Materials.Add(Price("P",2));
        check(Cost(Calc([root with {Attribute="采购件"},child],d),"材料成本")==8.1m,"legacy purchase parent still accumulates child material");
        try {Calc([root,child with {Parent=1}],Data());check(false,"invalid parent rejected");} catch(InvalidDataException){check(true,"invalid parent rejected");}
        try {Calc([root,child],Data(),"invalid");check(false,"invalid tax rejected");} catch(InvalidDataException){check(true,"invalid tax rejected");}
    }
}
