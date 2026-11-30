"""Create a separate import package; preserve original fields and source files."""
import argparse,csv,json,hashlib
from collections import defaultdict
from pathlib import Path

def prepare(source, output):
    output.mkdir(parents=True,exist_ok=True)
    summary=[];removed=[];conflicts=[]
    keys={'委外子件重量':['品名'],'委外工艺单价':['工艺编号','委外供应商','品名','计价方式','生效日期'],
          '工序人工费率':['工艺编号','生效日期'],'品号工艺路线':['品号','工艺编号','工艺类型']}
    for path in sorted(source.rglob('*.csv')):
        raw=path.read_bytes()
        with path.open(encoding='utf-8-sig',newline='') as f:
            reader=csv.DictReader(f);headers=reader.fieldnames;rows=list(reader)
        seen={};unique=[];by_key=defaultdict(list)
        for line,row in enumerate(rows,2):
            assert None not in row and all(v is not None for v in row.values()),(path,line)
            full=tuple(row[h] for h in headers)
            if full in seen:
                removed.append([path.name,line,seen[full],'整行各字段完全相同，保留首次出现行']);continue
            seen[full]=line;unique.append(row)
            if path.stem in keys:by_key[tuple(row[k] for k in keys[path.stem])].append(line)
        for key,lines in by_key.items():
            if len(lines)>1:conflicts.append([path.name,' / '.join(key),'、'.join(map(str,lines)),'标识相同但整行不同，全部保留待核对'])
        target=output/path.relative_to(source);target.parent.mkdir(parents=True,exist_ok=True)
        with target.open('w',encoding='utf-8-sig',newline='') as f:
            w=csv.DictWriter(f,fieldnames=headers);w.writeheader();w.writerows(unique)
        with target.open(encoding='utf-8-sig',newline='') as f:assert list(csv.DictReader(f))==unique
        assert path.read_bytes()==raw
        summary.append({'file':path.name,'original':len(rows),'kept':len(unique),'removed':len(rows)-len(unique),'sha256_original':hashlib.sha256(raw).hexdigest()})
    for name,header,rows in [('完全重复合并记录.csv',['文件','合并行号','保留行号','说明'],removed),('内容冲突待核对.csv',['文件','标识字段组合','原文件行号','说明'],conflicts)]:
        with (output/name).open('w',encoding='utf-8-sig',newline='') as f:
            w=csv.writer(f);w.writerow(header);w.writerows(rows)
    result={'datasets':summary,'exact_duplicates_removed':len(removed),'conflict_groups':len(conflicts)}
    (output/'清理结果.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps(result,ensure_ascii=False))
    return result

if __name__=='__main__':
    p=argparse.ArgumentParser();p.add_argument('--source',type=Path,required=True);p.add_argument('--output',type=Path,required=True);a=p.parse_args()
    if a.output.resolve()==a.source.resolve() or a.source.resolve() in a.output.resolve().parents:raise ValueError('输出必须在来源目录之外')
    prepare(a.source,a.output)
