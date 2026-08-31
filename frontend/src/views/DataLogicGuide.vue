<script setup>
import { computed, ref, watch } from 'vue'
import { renderMd } from '../md'
import guideSource from '../../../系统数据取值逻辑说明.md?raw'

const source = guideSource.replace(/\r\n/g, '\n')
const search = ref('')
const selectedKey = ref('common')

const updatedAt = source.match(/^>\s*最近更新：(.+)$/m)?.[1]?.trim() || '随系统版本更新'

function sectionAt(headingPattern, key, title, group, kind = 'reference') {
  const match = headingPattern.exec(source)
  if (!match) return null
  const start = match.index
  const rest = source.slice(start + match[0].length)
  const next = rest.search(/^##\s+(?:\d+[A-Z]?\.\s+|[一二三四五六七八九十]+、)/m)
  const end = next < 0 ? source.length : start + match[0].length + next
  return { key, title, group, kind, markdown: source.slice(start, end).trim() }
}

function parseEntries() {
  const entries = []
  const common = sectionAt(/^##\s+一、全系统共同口径$/m, 'common', '全系统共同口径', '基础口径')
  if (common) entries.push(common)

  const modules = [...source.matchAll(/^##\s+(\d+[A-Z]?)\.\s+(.+)$/gm)]
  for (const match of modules) {
    const number = match[1]
    const value = Number.parseInt(number, 10)
    const rest = source.slice(match.index + match[0].length)
    const next = rest.search(/^##\s+(?:\d+[A-Z]?\.\s+|[一二三四五六七八九十]+、)/m)
    const end = next < 0 ? source.length : match.index + match[0].length + next
    const group = value <= 9 ? '经营分析' : value === 10 ? '数据导入导出' : value <= 13 ? '预算管理' : '系统设置'
    entries.push({
      key: `module-${number.toLowerCase()}`,
      number,
      title: match[2].trim(),
      group,
      kind: 'module',
      markdown: source.slice(match.index, end).trim()
    })
  }

  const differences = sectionAt(/^##\s+六、容易忘记的口径差异$/m, 'differences', '容易忘记的口径差异', '口径速查')
  const relations = sectionAt(/^##\s+七、主要关联键速查$/m, 'relations', '主要关联键速查', '口径速查')
  if (differences) entries.push(differences)
  if (relations) entries.push(relations)
  return entries
}

const entries = parseEntries()
const groups = computed(() => [...new Set(entries.map((item) => item.group))])
const normalizedSearch = computed(() => search.value.trim().toLocaleLowerCase())
const filteredEntries = computed(() => {
  const keyword = normalizedSearch.value
  if (!keyword) return entries
  return entries.filter((item) => `${item.number || ''} ${item.title} ${item.group} ${item.markdown}`.toLocaleLowerCase().includes(keyword))
})
const activeEntry = computed(() => filteredEntries.value.find((item) => item.key === selectedKey.value) || filteredEntries.value[0] || null)
const activeHtml = computed(() => renderMd(activeEntry.value?.markdown || ''))
const moduleCount = entries.filter((item) => item.kind === 'module').length

function itemsForGroup(group) {
  return filteredEntries.value.filter((item) => item.group === group)
}

function selectEntry(key) {
  selectedKey.value = key
  document.querySelector('.logic-content')?.scrollTo({ top: 0, behavior: 'auto' })
}

watch(filteredEntries, (items) => {
  if (items.length && !items.some((item) => item.key === selectedKey.value)) selectedKey.value = items[0].key
})
</script>

<template>
  <div class="logic-page">
    <header class="logic-hero">
      <div>
        <span class="logic-kicker">SYSTEM DATA DICTIONARY</span>
        <h2>数据取值逻辑说明</h2>
        <p>查看页面数据从哪里来、如何筛选和计算，以及数据缺失时系统怎样处理。</p>
      </div>
      <div class="logic-summary" aria-label="说明书概况">
        <span><b>{{ moduleCount }}</b><small>业务模块</small></span>
        <span><b>{{ entries.length }}</b><small>说明章节</small></span>
        <span><b>{{ updatedAt }}</b><small>口径更新时间</small></span>
      </div>
    </header>

    <div class="logic-search">
      <span aria-hidden="true">⌕</span>
      <input v-model="search" type="search" placeholder="搜索指标、字段、数据表或计算公式，例如：毛利率、标准成本、fact_sales" aria-label="搜索取值逻辑" />
      <button v-if="search" type="button" @click="search = ''">清除</button>
    </div>

    <div class="logic-mobile-select">
      <label for="logic-module">当前章节</label>
      <select id="logic-module" :value="activeEntry?.key" @change="selectEntry($event.target.value)">
        <option v-for="item in filteredEntries" :key="item.key" :value="item.key">{{ item.number ? `${item.number}. ` : '' }}{{ item.title }}</option>
      </select>
    </div>

    <div v-if="filteredEntries.length" class="logic-workspace">
      <aside class="logic-nav" aria-label="数据取值逻辑章节">
        <template v-for="group in groups" :key="group">
          <section v-if="itemsForGroup(group).length">
            <h3>{{ group }}</h3>
            <button
              v-for="item in itemsForGroup(group)"
              :key="item.key"
              type="button"
              :class="{ active: activeEntry?.key === item.key }"
              @click="selectEntry(item.key)"
            >
              <span v-if="item.number">{{ item.number }}</span>
              <span v-else>•</span>
              <b>{{ item.title }}</b>
            </button>
          </section>
        </template>
      </aside>

      <main class="logic-content">
        <div class="logic-content-head">
          <div>
            <span>{{ activeEntry?.group }}</span>
            <strong>{{ activeEntry?.number ? `模块 ${activeEntry.number}` : '通用说明' }}</strong>
          </div>
          <small>内容取自系统统一口径文档 · {{ updatedAt }}</small>
        </div>
        <article class="logic-markdown" v-html="activeHtml"></article>
      </main>
    </div>

    <div v-else class="logic-empty">
      <b>没有找到“{{ search }}”相关说明</b>
      <span>可尝试搜索页面名称、指标名称、字段名或数据表名。</span>
      <button type="button" class="btn o" @click="search = ''">清除搜索</button>
    </div>
  </div>
</template>

<style scoped>
.logic-page{display:flex;flex-direction:column;gap:14px;min-height:calc(100vh - 112px)}
.logic-hero{display:flex;align-items:flex-end;justify-content:space-between;gap:24px;padding:20px 22px;border:1px solid var(--line);border-radius:14px;background:linear-gradient(135deg,var(--surface-panel),var(--accent-finance-soft));box-shadow:var(--shadow-panel)}
.logic-kicker{display:block;margin-bottom:5px;color:var(--accent-finance);font-size:9px;font-weight:800;letter-spacing:.16em}.logic-hero h2{margin:0 0 6px;font-size:24px}.logic-hero p{margin:0;color:var(--mut);font-size:12px;line-height:1.6}
.logic-summary{display:flex;align-items:stretch;flex:0 0 auto;border:1px solid var(--line);border-radius:10px;background:var(--surface-panel);overflow:hidden}.logic-summary span{display:flex;min-width:94px;padding:9px 13px;flex-direction:column;justify-content:center;border-left:1px solid var(--line)}.logic-summary span:first-child{border-left:0}.logic-summary b{font-size:15px;line-height:1.35}.logic-summary small{margin-top:2px;color:var(--mut);font-size:9px}
.logic-search{height:44px;display:flex;align-items:center;gap:9px;padding:0 13px;border:1px solid var(--line);border-radius:10px;background:var(--surface-panel);box-shadow:var(--shadow-panel)}.logic-search>span{color:var(--accent-finance);font-size:20px}.logic-search input{min-width:0;flex:1;border:0!important;outline:0;background:transparent!important;box-shadow:none!important}.logic-search button{border:0;background:transparent;color:var(--accent-finance);font-size:11px;cursor:pointer}
.logic-workspace{display:grid;grid-template-columns:238px minmax(0,1fr);gap:14px;min-height:660px}.logic-nav,.logic-content{border:1px solid var(--line);border-radius:12px;background:var(--surface-panel);box-shadow:var(--shadow-panel)}
.logic-nav{max-height:calc(100vh - 190px);padding:10px;overflow:auto;position:sticky;top:76px;align-self:start}.logic-nav section+section{margin-top:13px}.logic-nav h3{margin:3px 8px 6px;color:var(--text-faint);font-size:9px;letter-spacing:.08em}.logic-nav button{width:100%;display:grid;grid-template-columns:25px minmax(0,1fr);align-items:center;gap:7px;padding:7px 8px;border:1px solid transparent;border-radius:7px;background:transparent;color:var(--text-body);text-align:left;cursor:pointer}.logic-nav button:hover{background:var(--surface-hover)}.logic-nav button.active{border-color:var(--accent-finance);background:var(--accent-finance-soft);color:var(--accent-finance)}.logic-nav button span{font-size:9px;text-align:center}.logic-nav button b{min-width:0;font-size:11px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.logic-content{min-width:0;padding:0 24px 28px;overflow:auto}.logic-content-head{display:flex;align-items:center;justify-content:space-between;gap:16px;margin:0 -24px 20px;padding:13px 24px;border-bottom:1px solid var(--line);position:sticky;top:0;z-index:2;background:color-mix(in srgb,var(--surface-panel) 94%,transparent);backdrop-filter:blur(10px)}.logic-content-head>div{display:flex;align-items:center;gap:8px}.logic-content-head span{color:var(--mut);font-size:10px}.logic-content-head strong{padding-left:8px;border-left:1px solid var(--line);font-size:11px}.logic-content-head small{color:var(--text-faint);font-size:9px}
.logic-markdown{max-width:1080px;color:var(--text-body);font-size:12px;line-height:1.75}.logic-markdown :deep(h2){margin:2px 0 18px;font-size:21px}.logic-markdown :deep(h3){margin:24px 0 9px;padding-left:10px;border-left:3px solid var(--accent-finance);font-size:15px}.logic-markdown :deep(h4){margin:18px 0 7px;font-size:13px}.logic-markdown :deep(p){margin:7px 0;color:var(--text-muted)}.logic-markdown :deep(ul),.logic-markdown :deep(ol){margin:8px 0;padding-left:23px}.logic-markdown :deep(li){margin:4px 0}.logic-markdown :deep(code){padding:2px 5px;border:1px solid var(--line);border-radius:4px;background:var(--surface-raised);color:var(--accent-finance);font-family:Consolas,monospace;font-size:10px}.logic-markdown :deep(table){width:100%;margin:10px 0 18px;border-collapse:separate;border-spacing:0;border:1px solid var(--line);border-radius:8px;overflow:hidden}.logic-markdown :deep(th){background:var(--surface-raised);color:var(--text-body);font-weight:700}.logic-markdown :deep(th),.logic-markdown :deep(td){padding:8px 10px;border-right:1px solid var(--line);border-bottom:1px solid var(--line);text-align:left;vertical-align:top;font-size:11px;line-height:1.6}.logic-markdown :deep(tr:last-child td){border-bottom:0}.logic-markdown :deep(th:last-child),.logic-markdown :deep(td:last-child){border-right:0}.logic-markdown :deep(blockquote){margin:8px 0;padding:10px 13px;border-left:3px solid var(--accent-finance);background:var(--accent-finance-soft);color:var(--text-muted)}.logic-markdown :deep(hr){margin:24px 0;border:0;border-top:1px solid var(--line)}
.logic-empty{min-height:360px;display:flex;align-items:center;justify-content:center;flex-direction:column;gap:9px;border:1px dashed var(--line);border-radius:12px;background:var(--surface-panel)}.logic-empty span{color:var(--mut);font-size:11px}.logic-empty button{margin-top:6px}.logic-mobile-select{display:none}
@container page-content (max-width:900px){.logic-hero{align-items:flex-start;flex-direction:column}.logic-summary{width:100%}.logic-summary span{min-width:0;flex:1}.logic-workspace{grid-template-columns:190px minmax(0,1fr)}.logic-content{padding-left:16px;padding-right:16px}.logic-content-head{margin-left:-16px;margin-right:-16px;padding-left:16px;padding-right:16px}.logic-markdown{overflow-x:auto}}
@container page-content (max-width:650px){.logic-page{min-height:auto}.logic-hero{padding:16px}.logic-summary span{padding:8px}.logic-summary b{font-size:12px}.logic-workspace{display:block;min-height:0}.logic-nav{display:none}.logic-mobile-select{display:flex;align-items:center;gap:8px}.logic-mobile-select label{font-size:10px;color:var(--mut);white-space:nowrap}.logic-mobile-select select{min-width:0;flex:1}.logic-content{padding-bottom:20px}.logic-content-head{position:static;align-items:flex-start;flex-direction:column;gap:4px}.logic-markdown :deep(table){min-width:640px}}
@media print{.logic-hero,.logic-search,.logic-nav,.logic-mobile-select{display:none!important}.logic-workspace{display:block}.logic-content{border:0;box-shadow:none;padding:0;overflow:visible}.logic-content-head{position:static;margin:0 0 15px;padding:0 0 10px}.logic-markdown{max-width:none}}
</style>
