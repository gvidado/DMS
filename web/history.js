'use strict';
window.HistoryRequests={
  async json(path,{body,controller=new AbortController(),timeout=15000,onBatch}={}){
    let expired=false;
    const csrf=app.user?.csrf;
    const tracked=body!==undefined&&(path==='query'||path==='curve');
    const requestId=tracked?Array.from(crypto.getRandomValues(new Uint8Array(16)),b=>b.toString(16).padStart(2,'0')).join(''):'';
    const headers={'Content-Type':'application/json','X-CSRF-Token':csrf};
    const cancel=()=>{if(requestId)fetch('/api/history/cancel',{method:'POST',headers,body:JSON.stringify({requestId}),keepalive:true}).catch(()=>{});};
    const timer=setTimeout(()=>{expired=true;controller.abort();},timeout);
    controller.signal.addEventListener('abort',cancel,{once:true});
    if(tracked)window.addEventListener('pagehide',cancel,{once:true});
    try{
      const options={signal:controller.signal};
      if(body!==undefined)Object.assign(options,{method:'POST',headers,body:JSON.stringify(requestId?{...body,requestId}:body)});
      const response=await fetch('/api/history/'+path,options);
      if(response.ok&&onBatch&&response.headers.get('content-type')?.includes('application/x-ndjson')){
        const reader=response.body.getReader(),decoder=new TextDecoder();
        let buffered='';
        try{
          for(;;){
            const {value,done}=await reader.read();
            if(done)break;
            buffered+=decoder.decode(value,{stream:true});
            let end;
            while((end=buffered.indexOf('\n'))>=0){
              const item=JSON.parse(buffered.slice(0,end));buffered=buffered.slice(end+1);
              if(item.error)throw Error(item.error);
              if(item.done)return item;
              onBatch(item);
            }
          }
          throw Error('历史查询未完整返回，请重新查询');
        }finally{reader.cancel().catch(()=>{});}
      }
      const result=await response.json();
      if(!response.ok)throw Error(result.error||'历史查询请求失败');
      return result;
    }catch(error){
      if(expired)throw Error('历史服务响应超时，请缩小时间范围或稍后重试');
      throw error;
    }finally{clearTimeout(timer);controller.signal.removeEventListener('abort',cancel);window.removeEventListener('pagehide',cancel);}
  }
};

window.HistoryUI=(()=>{
  const queryView=element('section','view hidden'),configView=element('section','view hidden'),chooser=window.HistoryFilters,curve=window.HistoryCurveUI;
  queryView.id='view-history';configView.id='view-history-config';
  document.querySelector('.page-content').append(queryView,configView);
  names['history']=['历史查询','按北京时间查询参数、SPP 包和监视到的指令。'];
  names['history-config']=['历史存储配置','设置 PostgreSQL 连接并控制历史保存。'];
  const h=id=>document.getElementById(id);
  queryView.innerHTML=`<section class="panel">
    <div class="panel-heading"><h2>历史查询</h2><a href="/?view=history-config" target="_blank" rel="noopener" class="button">历史存储配置 ↗</a></div>
    <div class="section-pad">
      <div id="history-status" class="history-status" role="status"></div>
      <p id="history-storage-error" class="form-error" role="alert"></p>
      <div class="rule-toolbar"><nav id="history-types" class="history-types" aria-label="历史记录类别"></nav></div>
      <form id="history-query-form">
        <div class="history-query-time">
          <label>开始时间（北京时间）<input id="history-start" type="datetime-local" step="0.001" required></label>
          <label>结束时间（北京时间）<input id="history-end" type="datetime-local" step="0.001" required></label>
        </div>
        <label id="history-all-time-field" class="history-all-time"><input id="history-all-time" type="checkbox">不限时间</label>
        <div id="history-filters" class="history-filter-grid"></div>
        <div class="rule-toolbar">
          <button id="history-search" class="button primary" type="submit">查询</button>
          <button id="history-cancel-query" class="button hidden" type="button">取消查询</button>
          <button id="history-reset" class="button" type="button">重置筛选</button>
          <button id="history-options-refresh" class="button" type="button">刷新选项</button>
          <label id="history-page-size-field" class="history-page-size">每页条数
            <select id="history-page-size">
              <option value="100">100 条</option><option value="1000">1000 条</option>
              <option value="2000">2000 条</option><option value="5000">5000 条</option><option value="10000">10000 条</option>
            </select>
          </label>
          <button id="history-export" class="button" type="button">导出参数历史Excel</button>
          <span id="history-query-summary" class="muted small-text"></span>
        </div>
        <p id="history-query-error" class="form-error" role="alert"></p>
      </form>
    </div>
    <div id="history-columns" class="history-column-nav hidden">
      <span id="history-column-label"></span><div>
        <button id="history-column-prev" class="button small" type="button">上一组参数</button>
        <button id="history-column-next" class="button small" type="button">下一组参数</button>
      </div>
    </div>
    <div id="history-list" class="table-scroll history-table-scroll"><table class="data-table"><thead id="history-table-head"></thead><tbody id="history-table-rows"></tbody></table></div>
    <div id="history-pagination" class="section-pad current-table-pagination"><span id="history-page-label"></span><div>
      <button id="history-prev" class="button small" disabled>上一页</button>
      <button id="history-next" class="button small" disabled>下一页</button>
    </div></div><div id="history-curve-module"></div></section>`;
  configView.innerHTML=`<section class="panel">
    <div class="panel-heading"><h2>PostgreSQL 历史存储</h2></div>
    <div class="section-pad">
      <div id="history-config-status" class="history-status" role="status"></div>
      <div class="rule-toolbar">
        <button id="history-recording-start" class="button primary" type="button">启动数据库保存</button>
        <button id="history-recording-stop" class="button" type="button">停止数据库保存</button>
      </div>
      <p class="muted small-text">停止后，已进队列的数据继续写入，停止期间收到的数据跳过入库。实时监听、判读和已有记录查询可继续使用。</p>
      <p id="history-recording-error" class="form-error" role="alert"></p>
      <p id="history-config-storage-error" class="form-error" role="alert"></p>
      <p id="history-config-error" class="form-error" role="alert"></p>
      <p id="history-config-access" class="muted"></p>
      <form id="history-config-form">
        <div class="form-grid">
          <label>写入间隔（毫秒）<input id="history-flush" type="number" min="100" max="10000" value="1000"></label>
        </div>
        <div class="form-grid">
            <label>地址<input id="history-db-host" value="127.0.0.1"></label>
            <label>端口<input id="history-db-port" type="number" min="1" max="65535" value="5432"></label>
            <label>数据库名<input id="history-db-name" value="telemetry_history"></label>
            <label>账号<input id="history-db-user" value="telemetry_ingest" autocomplete="off"></label>
            <label>密码<input id="history-db-password" type="password" autocomplete="new-password"></label>
        </div>
        <div class="rule-toolbar">
          <button id="history-config-save" class="button primary" type="submit">保存存储配置</button>
          <button id="history-test-connection" class="button" type="button">测试已保存的连接</button>
          <button id="history-config-reload" class="button" type="button">取消修改 / 重新载入</button>
        </div>
      </form>
    </div>
  </section>`;
  const detail=element('dialog','packet-dialog');detail.id='history-detail';
  detail.innerHTML=`<div class="dialog-heading"><h2>历史详情</h2><button id="history-detail-close" class="icon-button" aria-label="关闭历史详情">×</button></div>
    <div class="section-pad">
      <p id="history-detail-time" class="muted small-text"></p>
      <p id="history-detail-error" class="form-error" role="alert"></p>
      <label id="history-detail-spp-field" class="hidden">SPP源码<textarea id="history-detail-spp" class="mono" rows="8" readonly spellcheck="false"></textarea></label>
      <label id="history-detail-udp-field" class="hidden">旧版 UDP 源码<textarea id="history-detail-udp" class="mono" rows="8" readonly spellcheck="false"></textarea></label>
      <label id="history-detail-record-field" class="hidden">记录<textarea id="history-detail-json" class="mono" rows="9" readonly spellcheck="false"></textarea></label>
    </div>`;
  document.body.append(detail);

  const types=[['wide','参数历史'],['packets','SPP 包'],['commands','指令历史'],['curve','曲线绘制']];
  const packetColumns=[['time','时间'],['packet','SPP 包'],['apid','APID'],['sequence','帧计数'],['status','状态']];
  const commandColumns=[['time','时间'],['codes','指令编号'],['names','指令名称'],['sourcePort','来源端口'],
    ['destinationIP','目的 IP'],['destinationPort','目的端口'],['evidence','记录方式']];
  const labels={VALID_NEW:'有效新帧',DUPLICATE:'重复帧',INVALID:'异常',UNVERIFIED:'校验待确认',RAW_VALID:'原包校验通过',
    RAW_INVALID:'原包校验异常',NPCAP_CAPTURE:'监视到发送',PCAP_IMPORT_CAPTURE:'抓包文件',LOCAL_SEND_RESULT:'本系统发令',OBSERVED:'监视到发送'};

  let type='wide',settings=null,page=1,cursor='',next='',previous=[],generation=0,optionsGeneration=0,optionsError=false;
  const columnSize=32;
  const ROW_HEIGHT=36, ROW_BUFFER=6;
  let virtualPage=null,renderFrame=0;
  let columnOffset=0,columnTotal=0,visibleColumns=0,optionsDue=0,optionsRequest=null,detailRequest=null;
  let loading=false,exporting=false,configBusy=false,statusBusy=false,timeEdited=false,controller=null,utcAt=Date.now(),clockAt=performance.now();
  let storageState=null,recordingBusy=false,statusEpoch=0;
  function updateClock(info){
    const now=Date.parse(info.serverNowUtc||'');if(Number.isFinite(now)){utcAt=now;clockAt=performance.now();}
  }
  function now(){return utcAt+performance.now()-clockAt;}
  function inputTime(utc){return new Date(utc+8*3600000).toISOString().slice(0,23);}
  function time(value){return String(value||'—').replace('T',' ').replace(/(?:Z|[+-]\d{2}:\d{2})$/,'');}
  function allTime(){return type!=='curve'&&h('history-all-time').checked;}
  function clearPage(){
    controller?.abort();controller=null;generation++;loading=false;cursor=next='';page=1;previous=[];columnOffset=columnTotal=visibleColumns=0;
    h('history-query-summary').textContent='';h('history-query-error').textContent='';
    virtualPage=null;h('history-list').classList.remove('history-windowed');h('history-list').scrollTop=0;
    h('history-table-head').replaceChildren();h('history-table-rows').replaceChildren();h('history-page-label').textContent='';
  }
  function setInputs(){
    h('history-start').disabled=h('history-end').disabled=allTime();
    h('history-start').required=h('history-end').required=!allTime();
  }
  function resetFilters(){
    clearPage();timeEdited=false;h('history-all-time').checked=false;setInputs();
    h('history-start').value=inputTime(now()-3600000);h('history-end').value=inputTime(now());chooser.reset();
    if(type==='curve'){curve.invalidate();curve.setParameters(chooser.selectedParameters());}
  }
  function controls(){
    const isCurve=type==='curve';
    for(const id of ['history-search','history-export','history-query-summary','history-all-time-field','history-list','history-pagination'])
      h(id).classList.toggle('hidden',isCurve);
    setInputs();curve.setVisible(isCurve);
    h('history-cancel-query').classList.toggle('hidden',!loading||isCurve);
    h('history-columns').classList.toggle('hidden',type!=='wide'||columnTotal<=columnSize);
    h('history-page-size-field').classList.toggle('hidden',type!=='wide');
    h('history-column-prev').disabled=loading||columnOffset===0;
    h('history-column-next').disabled=loading||columnOffset+visibleColumns>=columnTotal;
    h('history-search').disabled=loading;h('history-prev').disabled=loading||previous.length===0;
    h('history-next').disabled=loading||!next;h('history-export').disabled=exporting;
    h('history-export').textContent=type==='wide'?'导出参数历史Excel':'导出筛选结果CSV';
    for(const button of h('history-types').querySelectorAll('button')){
      const active=button.dataset.type===type;button.classList.toggle('active',active);button.setAttribute('aria-pressed',String(active));
    }
    const storageLocked=configBusy||recordingBusy||!app.user?.admin;
    for(const input of h('history-config-form').querySelectorAll('input,button'))input.disabled=storageLocked;
    h('history-recording-start').disabled=storageLocked||!storageState?.databaseEnabled||storageState.enabled;
    h('history-recording-stop').disabled=storageLocked||!storageState?.enabled;
    chooser.setType(type);
  }
  for(const [key,label] of types){
    const button=element('button','button',label);button.type='button';button.dataset.type=key;
    button.addEventListener('click',()=>{
      if(type===key)return;clearPage();type=key;controls();
      if(type==='curve'){curve.setParameters(chooser.selectedParameters());loadOptions();}else search();
    });
    h('history-types').append(button);
  }
  curve.mount(h('history-curve-module'),values,()=>h('history-query-form').reportValidity());
  chooser.mount(h('history-filters'),()=>{clearPage();controls();if(type==='curve'){curve.invalidate();curve.setParameters(chooser.selectedParameters());}},()=>loadOptions());
  resetFilters();
  function values(){
    return {type,allTime:allTime(),start:h('history-start').value,end:h('history-end').value,...chooser.values()};
  }
  async function loadOptions(refresh=false){
    if(optionsRequest||!app.user||(!refresh&&performance.now()<optionsDue))return;
    const expected=++optionsGeneration,request=optionsRequest=new AbortController();
    h('history-options-refresh').disabled=true;
    chooser.setLoadStatus('正在读取筛选选项…');
    try{
      const data=await HistoryRequests.json('options'+(refresh?'?refresh=true':''),{controller:request,timeout:12000});
      if(expected!==optionsGeneration)return;
      optionsDue=performance.now()+2500;
      chooser.setLoadStatus('');
      if(optionsError){optionsError=false;h('history-query-error').textContent='';}
      updateClock(data);chooser.update(data);
      if(type==='curve')curve.setParameters(chooser.selectedParameters());
      if(!timeEdited&&!allTime()){h('history-start').value=inputTime(now()-3600000);h('history-end').value=inputTime(now());}
    }catch(error){
      if(expected===optionsGeneration&&error.name!=='AbortError'){
        optionsDue=performance.now()+15000;optionsError=true;h('history-query-error').textContent=error.message;
        chooser.setLoadStatus(error.message);
      }
    }finally{
      if(optionsRequest===request){optionsRequest=null;h('history-options-refresh').disabled=false;}
    }
  }
  function showStorageStatus(state){
    storageState=state;
    const label=state.enabled?'正在保存':state.draining?'停止收集，待写入数据正在收尾':state.databaseEnabled?'保存已停止':'数据库未配置';
    const message='PostgreSQL · '+label+' · 待写入 '+state.queued+' 条'+(state.pending?' · 配置待生效':'');
    for(const id of ['history-status','history-config-status'])h(id).textContent=message;
    for(const id of ['history-storage-error','history-config-storage-error'])h(id).textContent=state.archiveError||'';
    controls();
  }
  async function status(){
    if(statusBusy||recordingBusy||!app.user)return;
    statusBusy=true;
    const user=app.user,epoch=++statusEpoch;
    try{
      const state=await HistoryRequests.json('status',{timeout:6000});
      if(app.user===user&&epoch===statusEpoch)showStorageStatus(state);
    }catch(error){
      if(app.user!==user||epoch!==statusEpoch)return;
      storageState=null;controls();
      for(const id of ['history-storage-error','history-config-storage-error'])h(id).textContent=error.message;
    }
    finally{statusBusy=false;}
  }
  async function setRecording(action){
    if(configBusy||recordingBusy||!app.user?.admin)return;
    const user=app.user;
    statusEpoch++;recordingBusy=true;controls();h('history-recording-error').textContent='';
    try{
      const state=await HistoryRequests.json('recording',{body:{action},timeout:22000});
      if(app.user===user)showStorageStatus(state);
    }catch(error){if(app.user===user)h('history-recording-error').textContent=error.message;}
    finally{recordingBusy=false;controls();status();}
  }
  function renderRow(row,cells,compact,withDetail,index){
      const tr=element('tr');
      if(row.id)tr.dataset.historyId=row.id;
      if(index!=null)tr.setAttribute('aria-rowindex',String(index+2));
      for(let i=0;i<cells.length;i++){
        const key=cells[i][0],raw=compact?row[i]:row[key]??row.values?.[key]?.value;
        let shown=raw??'—';
        if(key==='time')shown=time(raw);
        else if(Array.isArray(raw))shown=raw.join('、');
        else if(key==='status'||key==='evidence')shown=labels[raw]??shown;
        const cell=element('td',key==='time'?'history-time-cell mono small-text':'small-text',String(shown));
        if(index!=null)cell.title=String(shown);
        tr.append(cell);
      }
      if(withDetail){
        const td=element('td'),button=element('button','text-button','查看详情');button.type='button';
        button.addEventListener('click',()=>showDetail(row.id));td.append(button);tr.append(td);
      }
      return tr;
  }
  function spacer(height,columns){
    const row=element('tr','history-spacer'),cell=element('td');cell.colSpan=columns;cell.style.height=height+'px';
    row.setAttribute('aria-hidden','true');row.append(cell);return row;
  }
  function drawWindow(){
    if(!virtualPage)return;
    const {rows,cells,compact}=virtualPage,list=h('history-list');
    const top=Math.max(0,list.scrollTop-h('history-table-head').offsetHeight);
    const first=Math.max(0,Math.floor(top/ROW_HEIGHT)-ROW_BUFFER);
    const last=Math.min(rows.length,Math.ceil((top+list.clientHeight)/ROW_HEIGHT)+ROW_BUFFER);
    if(first===virtualPage.first&&last===virtualPage.last)return;
    virtualPage.first=first;virtualPage.last=last;
    const append=document.createDocumentFragment();
    append.append(spacer(first*ROW_HEIGHT,cells.length));
    for(let i=first;i<last;i++)append.append(renderRow(rows[i],cells,compact,false,i));
    append.append(spacer((rows.length-last)*ROW_HEIGHT,cells.length));
    h('history-table-rows').replaceChildren(append);
  }
  function scheduleWindow(){
    if(virtualPage&&!renderFrame)renderFrame=requestAnimationFrame(()=>{renderFrame=0;drawWindow();});
  }
  function render(result,progressive=false,shownPage=page){
    const cells=type==='wide'?[['time','时间'],['packet','SPP 包'],...(result.columns||[]).map(column=>[column.key,column.label])]:
      type==='packets'?packetColumns:commandColumns;
    const compact=result.rowFormat==='cells',withDetail=type!=='wide',head=element('tr'),append=document.createDocumentFragment();
    for(const [key,title] of cells)head.append(element('th',key==='time'?'history-time-cell':'',title));
    if(withDetail)head.append(element('th','','操作'));
    const list=h('history-list'),table=list.firstElementChild,windowed=type==='wide'&&((progressive&&result.rows.length>0)||result.rows.length>200);
    list.classList.toggle('history-windowed',windowed);
    table.style.width=windowed?(205+145*(cells.length-1))+'px':'';
    if(windowed)table.setAttribute('aria-rowcount',String(result.rows.length+1));else table.removeAttribute('aria-rowcount');
    h('history-table-head').replaceChildren(head);
    list.scrollTop=0;
    virtualPage=windowed?{rows:result.rows,cells,compact,first:-1,last:-1}:null;
    if(windowed)drawWindow();
    else for(const row of result.rows)append.append(renderRow(row,cells,compact,withDetail));
    if(!result.rows.length){
      const tr=element('tr'),td=element('td','muted','没有符合条件的历史记录');td.colSpan=cells.length+(withDetail?1:0);
      tr.append(td);append.append(tr);
    }
    if(!windowed)h('history-table-rows').replaceChildren(append);
    h('history-page-label').textContent='第 '+shownPage+' 页 · 本页 '+result.rows.length+' 条';
    if(type==='wide'){
      columnOffset=result.columnOffset||0;columnTotal=result.columnTotal||0;visibleColumns=result.columns?.length||0;
      h('history-column-label').textContent='参数列 '+(columnOffset+1)+'–'+(columnOffset+visibleColumns)+' / '+columnTotal;
    }
  }
  async function search({refreshEnd=false,targetColumn=columnOffset,targetCursor=cursor,targetPage=page,targetPrevious=previous}={}){
    if(type==='curve'||!app.user||!h('history-query-form').reportValidity())return;
    if(refreshEnd&&!timeEdited&&!allTime())h('history-end').value=inputTime(now());
    controller?.abort();const request=controller=new AbortController(),token=++generation;
    loading=true;controls();h('history-query-error').textContent='';
    h('history-query-summary').textContent='正在查询…';
    let partial=null;
    try{
      const started=performance.now();
      const wide=type==='wide',size=wide?Number(h('history-page-size').value):100;
      const progressive=wide&&size>500&&typeof ReadableStream!=='undefined';
      const result=await HistoryRequests.json('query',{controller:request,timeout:size>500?38000:15000,
        body:{...values(),cursor:targetCursor,size,compactRows:wide,columnSize:wide?columnSize:0,columnOffset:targetColumn,progressive},
        onBatch:progressive?batch=>{
          if(token!==generation)return;
          if(!partial){
            partial=batch;updateClock(batch);render(batch,true,targetPage);
            h('history-query-summary').textContent='已显示首批结果，正在读取本页…';
          }else{
            for(const row of batch.rows)partial.rows.push(row);
            h('history-list').firstElementChild.setAttribute('aria-rowcount',String(partial.rows.length+1));
            h('history-page-label').textContent='第 '+targetPage+' 页 · 本页 '+partial.rows.length+' 条（加载中）';
            virtualPage.last=-1;scheduleWindow();
          }
        }:null});
      if(token!==generation)return;
      cursor=targetCursor;page=targetPage;previous=targetPrevious;
      next=result.cursor||'';
      if(partial)h('history-page-label').textContent='第 '+page+' 页 · 本页 '+partial.rows.length+' 条';
      else{updateClock(result);render(result);}
      h('history-query-summary').textContent='时间从早到晚 · '+Math.round(performance.now()-started)+' ms';
    }catch(error){
      if(token===generation){
        if(partial){clearPage();controls();}
        if(error.name==='AbortError')h('history-query-summary').textContent='已取消查询';
        else{h('history-query-summary').textContent='';h('history-query-error').textContent=error.message;}
      }
    }finally{if(token===generation){loading=false;controller=null;controls();}}
  }
  async function showDetail(id){
    detailRequest?.abort();const request=detailRequest=new AbortController();
    detail.showModal();const token=generation;
    for(const key of ['time','error'])h('history-detail-'+key).textContent='';
    for(const key of ['spp','udp','record'])h('history-detail-'+key+'-field').classList.add('hidden');
    try{
      const result=await HistoryRequests.json('detail?id='+encodeURIComponent(id),{controller:request,timeout:10000});
      if(token!==generation||!detail.open)return;
      h('history-detail-time').textContent=time(result.time)+' · '+(result.eventTimeSource||'服务器记录时间');
      h('history-detail-spp').value=result.sppHex||'';h('history-detail-udp').value=result.udpHex||'';
      h('history-detail-json').value=result.recordJson||'';
      h('history-detail-spp-field').classList.toggle('hidden',!result.sppHex);
      h('history-detail-udp-field').classList.toggle('hidden',!result.udpHex);
      h('history-detail-record-field').classList.toggle('hidden',!result.recordJson);
    }catch(error){if(detailRequest===request&&error.name!=='AbortError')h('history-detail-error').textContent=error.message;}
    finally{if(detailRequest===request)detailRequest=null;}
  }
  async function exportRows(){
    if(exporting||!h('history-query-form').reportValidity())return;
    exporting=true;controls();
    try{
      const result=await HistoryRequests.json('export-ticket',{body:values()});
      if(!/^\/api\/history\/export\.(?:csv|xlsx)\?/.test(result.url))throw Error('导出地址无效');
      const link=element('a');link.href=result.url;link.download=type==='wide'?'parameter-history.xlsx':'history-'+type+'.csv';
      document.body.append(link);link.click();link.remove();
    }catch(error){h('history-query-error').textContent=error.message;}
    finally{exporting=false;controls();}
  }
  async function loadConfig(){
    if(!app.user?.admin){h('history-config-access').textContent='存储配置由管理员管理。';controls();return;}
    try{
      settings=await HistoryRequests.json('config');
      h('history-flush').value=settings.FlushMilliseconds;
      h('history-db-host').value=settings.Host;h('history-db-port').value=settings.Port;
      h('history-db-name').value=settings.Database;h('history-db-user').value=settings.Username;
      h('history-db-password').value='';h('history-db-password').placeholder=settings.hasPassword?'留空保留已保存密码':'填写数据库账号密码';
    }catch(error){h('history-config-error').textContent=error.message;}
    controls();
  }
  h('history-config-form').addEventListener('submit',async event=>{
    event.preventDefault();if(!settings||configBusy||recordingBusy)return;configBusy=true;controls();h('history-config-error').textContent='';
    try{
      const configuration={FlushMilliseconds:Number(h('history-flush').value),
        ArchiveEnabled:settings.ArchiveEnabled,DatabaseEnabled:true,
        Host:h('history-db-host').value.trim(),Port:Number(h('history-db-port').value),
        Database:h('history-db-name').value.trim(),Username:h('history-db-user').value.trim()};
      const password=h('history-db-password').value;
      const result=await HistoryRequests.json('config',{body:{revision:settings.Revision,configuration,...(password?{password}:{})}});
      await loadConfig();await status();toast(result.pending?'历史存储设置待生效':'历史存储设置已保存');
    }catch(error){h('history-config-error').textContent=error.message;}
    finally{configBusy=false;controls();}
  });
  h('history-test-connection').addEventListener('click',async()=>{
    h('history-config-error').textContent='';
    try{
      const result=await HistoryRequests.json('test',{body:{}});
      if(result.server.schema_ready!=='t'&&result.server.can_create!=='t')
        throw Error('连接正常，当前账号缺少创建历史表所需的权限');
      toast(result.server.schema_ready==='t'?'数据库连接正常，精简历史表已就绪':'数据库连接正常，首批历史数据写入时创建精简表');
    }catch(error){h('history-config-error').textContent=error.message;}
  });
  h('history-config-reload').addEventListener('click',loadConfig);
  h('history-recording-start').addEventListener('click',()=>setRecording('start'));
  h('history-recording-stop').addEventListener('click',()=>setRecording('stop'));
  h('history-query-form').addEventListener('submit',event=>{event.preventDefault();if(type==='curve')curve.submit();else{clearPage();search({refreshEnd:true});}});
  h('history-options-refresh').addEventListener('click',()=>{loadOptions(true);status();});
  h('history-reset').addEventListener('click',()=>{resetFilters();controls();search();});
  h('history-all-time').addEventListener('change',()=>{setInputs();clearPage();controls();});
  h('history-page-size').addEventListener('change',()=>{clearPage();controls();search();});
  h('history-list').addEventListener('scroll',scheduleWindow,{passive:true});
  new ResizeObserver(scheduleWindow).observe(h('history-list'));
  for(const id of ['history-start','history-end'])h(id).addEventListener('input',()=>{timeEdited=true;clearPage();controls();if(type==='curve')curve.invalidate();});
  h('history-prev').addEventListener('click',()=>search({targetCursor:previous[previous.length-1]||'',targetPage:page-1,targetPrevious:previous.slice(0,-1)}));
  h('history-next').addEventListener('click',()=>search({targetCursor:next,targetPage:page+1,targetPrevious:[...previous,cursor]}));
  h('history-column-prev').addEventListener('click',()=>search({targetColumn:Math.max(0,columnOffset-columnSize)}));
  h('history-column-next').addEventListener('click',()=>search({targetColumn:columnOffset+columnSize}));
  h('history-cancel-query').addEventListener('click',()=>controller?.abort());
  h('history-export').addEventListener('click',exportRows);
  h('history-detail-close').addEventListener('click',()=>detail.close());
  detail.addEventListener('close',()=>detailRequest?.abort());
  async function load(){
    if(app.view==='history-config'){await Promise.allSettled([status(),loadConfig()]);return;}
    controls();await status();
  }
  function reset(){
    optionsGeneration++;optionsDue=0;optionsRequest?.abort();optionsRequest=null;h('history-options-refresh').disabled=false;settings=null;h('history-db-password').value='';
    storageState=null;statusEpoch++;h('history-recording-error').textContent='';
    chooser.update({});chooser.setLoadStatus('');curve.reset();detail.close();resetFilters();controls();
  }
  setInterval(()=>{if(app.user&&app.view==='history-config'&&!document.hidden)status();},5000);
  controls();return{load,reset};
})();
