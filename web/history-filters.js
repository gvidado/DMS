'use strict';
window.HistoryFilters=(()=>{
  const specs=[
    ['parameter','history-parameter','参数筛选','parameters'],
    ['packet','history-packet','SPP 包','packets'],
    ['command','history-command','指令名称 / 代号','commands'],
    ['destination','history-destination','目的 IP','destinations'],
    ['status','history-status-filter','SPP 状态','statuses']
  ].map(([key,id,title,category])=>({key,id,title,category}));
  const dimensions=[
    {key:'namespace',id:'history-filter-stream',title:'数据流',category:'namespaces'},
    {key:'parameterPacket',id:'history-filter-packet-limit',title:'SPP 包',category:'parameterPackets'}
  ];
  const selected=new Map([...specs,...dimensions].map(item=>[item.key,new Set()]));
  let catalog={},type='wide',onChange=()=>{},onOpen=()=>{},active=null,draft=new Map(),page=1,searchTimer;
  let parameterChoicesKey='',parameterCache=null;
  const pageSize=160,chipLimit=12,$f=id=>document.getElementById(id);
  const dialog=element('dialog','parameter-dialog history-filter-dialog');dialog.id='history-filter-dialog';
  dialog.innerHTML=`<div class="dialog-heading"><h2 id="history-filter-title">选择查询条件</h2><button id="history-filter-close" type="button" class="icon-button" aria-label="关闭查询条件选择">×</button></div>
    <div class="selector-toolbar"><div class="search-field"><span>⌕</span><input id="history-filter-search" type="search" aria-label="搜索候选项" placeholder="搜索名称或代号" autocomplete="off"></div>
    <div class="selector-actions"><button id="history-filter-select-visible" type="button" class="text-button">勾选筛选结果</button><button id="history-filter-clear" type="button" class="text-button">清空</button></div></div>
    <p id="history-filter-load-status" class="history-filter-load-status" role="status" hidden></p>
    <div id="history-filter-dimensions" class="history-filter-dimensions"></div>
    <div id="history-filter-options" class="catalog-options"></div>
    <div class="history-choice-pagination"><span id="history-filter-page-note"></span><button id="history-filter-prev" type="button" class="button small">上一页</button><button id="history-filter-next" type="button" class="button small">下一页</button></div>
    <div class="dialog-footer"><span id="history-filter-total"></span><div><button id="history-filter-cancel" type="button" class="button">取消</button><button id="history-filter-save" type="button" class="button primary">确定选择</button></div></div>`;
  document.body.append(dialog);
  const labels={VALID_NEW:'有效新帧',DUPLICATE:'重复帧',INVALID:'无效报文',OUT_OF_ORDER:'晚到帧',UNRECOGNIZED:'未识别 SPP',
    CAPTURED:'已捕获',RAW_VALID:'原包校验通过',RAW_INVALID:'原包校验异常',OBSERVED:'监视到发送'};
  function label(item){return labels[item.value]||item.label||String(item.value);}
  function applies(key){
    if(type==='wide'||type==='curve')return key==='parameter';
    if(type==='packets')return ['packet','status','destination'].includes(key);
    return key==='command'||key==='destination';
  }
  function parameterChoices(streams,packets){
    const key=JSON.stringify([[...streams].sort(),[...packets].sort()]);
    if(parameterCache&&key===parameterChoicesKey)return parameterCache;
    const unique=new Map();
    for(const item of catalog.parameterLocations||catalog.parameters||[]){
      if(streams.size&&!streams.has(item.namespace))continue;
      if(packets.size&&!packets.has(item.packetId))continue;
      let option=unique.get(item.value);
      if(!option)unique.set(item.value,option={...item,packetNames:new Set()});
      if(item.packetName)option.packetNames.add(item.packetName);
    }
    parameterChoicesKey=key;
    parameterCache=[...unique.values()].map(item=>({...item,packetName:[...item.packetNames].join('、')}));
    return parameterCache;
  }
  function selectedParameters(){
    const parameters=selected.get('parameter');
    return parameterChoices(selected.get('namespace'),selected.get('parameterPacket'))
      .filter(item=>!parameters.size||parameters.has(item.value));
  }
  function choices(spec){return catalog[spec.category]||[];}
  function render(spec){
    const box=$f(spec.id);if(!box)return;
    const enabled=applies(spec.key),groups=spec.key==='parameter'?[...dimensions,spec]:[spec];
    box.classList.toggle('hidden',!enabled);
    box.querySelector('button[data-history-select]').disabled=!enabled;
    const count=groups.reduce((total,item)=>total+selected.get(item.key).size,0);
    box.querySelector('.history-filter-count').textContent=count?'已选 '+count+' 项':'全部';
    const fragment=document.createDocumentFragment();
    let rendered=0;
    for(const group of groups){
      const values=selected.get(group.key);
      if(!values.size||rendered>=chipLimit)continue;
      const items=new Map(choices(group).map(item=>[item.value,item]));
      for(const value of values){
        if(rendered>=chipLimit)break;rendered++;
        const title=(group===spec?'':group.title+' · ')+label(items.get(value)||{value});
        const chip=element('span','history-filter-chip');chip.title=title;chip.append(element('span','',title));
        const remove=element('button','','×');remove.type='button';remove.disabled=!enabled;remove.setAttribute('aria-label','移除'+title);
        remove.addEventListener('click',()=>{values.delete(value);render(spec);onChange();});chip.append(remove);fragment.append(chip);
      }
    }
    if(count>rendered)fragment.append(element('span','muted small-text','另有 '+(count-rendered)+' 项'));
    if(!count)fragment.append(element('span','muted small-text',spec.key==='parameter'?'按数据流、SPP 包或参数筛选':'未限定，查询全部'));
    box.querySelector('.history-filter-selected').replaceChildren(fragment);
  }
  function mount(host,changed,opened){
    onChange=changed;onOpen=opened;const fragment=document.createDocumentFragment();
    for(const spec of specs){
      const box=element('div','history-filter-card');box.id=spec.id;
      const heading=element('div','history-filter-card-heading');heading.append(element('span','',spec.title),element('span','history-filter-count'));
      const button=element('button','button small','选择');button.type='button';button.dataset.historySelect=spec.key;
      button.setAttribute('aria-label','选择'+spec.title);button.addEventListener('click',()=>open(spec));
      const row=element('div','history-filter-card-toolbar');row.append(heading,button);box.append(row,element('div','history-filter-selected'));fragment.append(box);
    }
    host.replaceChildren(fragment);specs.forEach(render);
  }
  function update(value){
    catalog=value||{};parameterCache=null;specs.forEach(render);
    if(active&&dialog.open){renderDimensions();renderChoices();}
  }
  function setLoadStatus(message){
    const status=$f('history-filter-load-status');status.textContent=message;status.hidden=!message;
  }
  function values(){
    const parameterMode=applies('parameter');
    return {namespace:parameterMode?[...selected.get('namespace')]:[],parameter:parameterMode?[...selected.get('parameter')]:[],
      packet:parameterMode?[...selected.get('parameterPacket')]:applies('packet')?[...selected.get('packet')]:[],
      command:applies('command')?[...selected.get('command')]:[],destination:applies('destination')?[...selected.get('destination')]:[],
      status:applies('status')?[...selected.get('status')]:[]};
  }
  function setType(value){if(type===value)return;type=value;specs.forEach(render);}
  function reset(){for(const set of selected.values())set.clear();specs.forEach(render);if(dialog.open)dialog.close();}
  function searchChoices(){
    if(!active)return[];
    const term=$f('history-filter-search').value.trim().toLocaleLowerCase();
    const items=active.key==='parameter'?parameterChoices(draft.get('namespace'),draft.get('parameterPacket')):choices(active);
    if(!term)return items;
    return items.filter(item=>[label(item),item.value,item.name,item.code,item.packetName].filter(Boolean).join(' ').toLocaleLowerCase().includes(term));
  }
  function renderDimensions(){
    const host=$f('history-filter-dimensions');host.hidden=active.key!=='parameter';
    if(host.hidden){host.replaceChildren();return;}
    const expanded=new Set([...host.querySelectorAll('details[open]')].map(box=>box.id));
    host.replaceChildren(...dimensions.map(spec=>{
      const box=element('details','history-dimension');box.id=spec.id;box.open=expanded.has(spec.id);
      const summary=element('summary','history-dimension-summary');box.append(summary);
      const list=element('div','history-dimension-list');box.append(list);
      const set=draft.get(spec.key);
      const refresh=()=>{summary.textContent=spec.title+' · '+(set.size?'已选 '+set.size+' 项':'全部');};
      refresh();
      for(const item of choices(spec)){
        const row=element('label','check-label');const checkbox=element('input');checkbox.type='checkbox';checkbox.value=item.value;checkbox.checked=set.has(item.value);
        checkbox.addEventListener('change',()=>{
          if(checkbox.checked)set.add(item.value);else set.delete(item.value);
          refresh();page=1;renderChoices();
        });
        row.append(checkbox,document.createTextNode(label(item)));list.append(row);
      }
      if(!list.children.length)list.append(element('span','muted small-text','暂无选项'));
      return box;
    }));
  }
  function total(matches){$f('history-filter-total').textContent='已选 '+draft.get(active.key).size+' 项 · 当前筛选 '+matches+' 项';}
  function renderChoices(){
    if(!active)return;
    const all=searchChoices(),pages=Math.max(1,Math.ceil(all.length/pageSize)),set=draft.get(active.key);
    page=Math.max(1,Math.min(page,pages));const fragment=document.createDocumentFragment();
    for(const item of all.slice((page-1)*pageSize,page*pageSize)){
      const row=element('label','catalog-option');const check=element('input');check.type='checkbox';check.value=item.value;check.checked=set.has(item.value);
      check.addEventListener('change',()=>{if(check.checked)set.add(item.value);else set.delete(item.value);total(all.length);});
      const text=element('div','option-label'),name=element('div','option-name',item.name||label(item)),code=item.code||item.reference||item.value;
      if(code&&code!==name.textContent)name.append(element('span','option-code',code));
      const meta=[item.namespace,item.packetName].filter(Boolean);text.append(name);
      if(meta.length)text.append(element('div','option-meta',meta.join(' · ')));
      row.append(check,text);fragment.append(row);
    }
    if(!all.length)fragment.append(element('p','catalog-empty muted','没有匹配的候选项。'));
    $f('history-filter-options').replaceChildren(fragment);total(all.length);
    $f('history-filter-page-note').textContent='第 '+page+' / '+pages+' 页';$f('history-filter-prev').disabled=page===1;$f('history-filter-next').disabled=page===pages;
  }
  function open(spec){
    active=spec;page=1;
    draft=new Map((spec.key==='parameter'?[spec,...dimensions]:[spec]).map(item=>[item.key,new Set(selected.get(item.key))]));
    $f('history-filter-title').textContent=spec.title;$f('history-filter-search').value='';
    renderDimensions();renderChoices();dialog.showModal();$f('history-filter-search').focus();onOpen();
  }
  for(const id of ['history-filter-close','history-filter-cancel'])$f(id).addEventListener('click',()=>dialog.close());
  dialog.addEventListener('close',()=>{clearTimeout(searchTimer);active=null;});
  $f('history-filter-search').addEventListener('input',()=>{clearTimeout(searchTimer);searchTimer=setTimeout(()=>{page=1;renderChoices();},120);});
  $f('history-filter-prev').addEventListener('click',()=>{page--;renderChoices();});
  $f('history-filter-next').addEventListener('click',()=>{page++;renderChoices();});
  $f('history-filter-select-visible').addEventListener('click',()=>{for(const item of searchChoices())draft.get(active.key).add(item.value);renderChoices();});
  $f('history-filter-clear').addEventListener('click',()=>{for(const set of draft.values())set.clear();renderDimensions();renderChoices();});
  $f('history-filter-save').addEventListener('click',()=>{
    if(!active)return;
    for(const [key,selection] of draft)selected.set(key,selection);
    render(active);dialog.close();onChange();
  });
  return{mount,update,values,selectedParameters,setType,reset,setLoadStatus};
})();
