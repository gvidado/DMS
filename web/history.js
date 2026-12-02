'use strict';
window.HistoryUI=(()=>{
  const queryView=element('section','view hidden'),configView=element('section','view hidden'),chooser=window.HistoryFilters;
  queryView.id='view-history';configView.id='view-history-config';
  document.querySelector('.page-content').append(queryView,configView);
  names['history']=['历史查询','按北京时间查询参数、SPP 包和监视到的指令。'];
  names['history-config']=['历史存储配置','设置本机历史库目录。'];
  const h=id=>document.getElementById(id);
  queryView.innerHTML=`<section class="panel">
    <div class="panel-heading"><h2>历史查询</h2><a href="/?view=history-config" target="_blank" rel="noopener" class="button">历史存储配置 ↗</a></div>
    <div class="section-pad">
      <div id="history-status" class="history-status" role="status"></div>
      <p id="history-storage-error" class="form-error" role="alert"></p>
      <div class="rule-toolbar"><nav id="history-types" class="history-types" aria-label="历史记录类别"></nav>
        <label id="history-legacy-choice" class="check-label hidden"><input id="history-legacy" type="checkbox">查询旧 PostgreSQL 记录</label></div>
      <form id="history-query-form">
        <div class="history-query-time">
          <label>开始时间（北京时间）<input id="history-start" type="datetime-local" step="0.001" required></label>
          <label>结束时间（北京时间）<input id="history-end" type="datetime-local" step="0.001" required></label>
        </div>
        <label class="history-all-time"><input id="history-all-time" type="checkbox">不限时间</label>
        <div id="history-filters" class="history-filter-grid"></div>
        <div class="rule-toolbar">
          <button id="history-search" class="button primary" type="submit">查询</button>
          <button id="history-reset" class="button" type="button">重置筛选</button>
          <button id="history-options-refresh" class="button" type="button">刷新选项</button>
          <button id="history-curve-open" class="button" type="button">绘制曲线</button>
          <button id="history-export" class="button" type="button">导出参数历史Excel</button>
          <span id="history-query-summary" class="muted small-text"></span>
        </div>
        <p id="history-query-error" class="form-error" role="alert"></p>
      </form>
    </div>
    <div class="table-scroll history-table-scroll"><table class="data-table"><thead id="history-table-head"></thead><tbody id="history-table-rows"></tbody></table></div>
    <div class="section-pad current-table-pagination"><span id="history-page-label"></span><div>
      <button id="history-prev" class="button small" disabled>上一页</button>
      <button id="history-next" class="button small" disabled>下一页</button>
    </div></div></section>`;
  configView.innerHTML=`<section class="panel">
    <div class="panel-heading"><h2>本机历史存储</h2></div>
    <div class="section-pad">
      <div id="history-config-status" class="history-status" role="status"></div>
      <p id="history-config-error" class="form-error" role="alert"></p>
      <p id="history-config-access" class="muted"></p>
      <form id="history-config-form">
        <div class="form-grid">
          <label>历史存储目录<input id="history-directory" placeholder="D:\\TelemetryHistory"><small>留空使用程序目录下的 data/history。</small></label>
          <label>写入间隔（毫秒）<input id="history-flush" type="number" min="100" max="10000" value="1000"></label>
          <label class="check-label"><input id="history-archive-enabled" type="checkbox">启用历史采集</label>
        </div>
        <details class="import-details">
          <summary>旧 PostgreSQL 查询设置</summary>
          <div class="form-grid">
            <label class="check-label"><input id="history-db-enabled" type="checkbox">允许查询旧 PostgreSQL 历史</label>
            <label>地址<input id="history-db-host" value="127.0.0.1"></label>
            <label>端口<input id="history-db-port" type="number" min="1" max="65535" value="5432"></label>
            <label>数据库名<input id="history-db-name" value="telemetry_history"></label>
            <label>账号<input id="history-db-user" value="telemetry_ingest" autocomplete="off"></label>
            <label>密码<input id="history-db-password" type="password" autocomplete="new-password"></label>
          </div>
          <button id="history-test-connection" class="button" type="button">测试已保存的旧库连接</button>
        </details>
        <div class="rule-toolbar">
          <button id="history-config-save" class="button primary" type="submit">保存存储配置</button>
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

  const types=[['wide','参数历史'],['packets','SPP 包'],['commands','指令历史']];
  const packetColumns=[['time','时间'],['packet','SPP 包'],['sourceIP','来源 IP'],['apid','APID'],['sequence','帧计数'],['status','状态']];
  const commandColumns=[['time','时间'],['codes','指令编号'],['names','指令名称'],['sourceIP','来源 IP'],['sourcePort','来源端口'],
    ['destinationIP','目的 IP'],['destinationPort','目的端口'],['evidence','记录方式']];
  const labels={VALID_NEW:'有效新帧',DUPLICATE:'重复帧',INVALID:'异常',UNVERIFIED:'校验待确认',RAW_VALID:'原包校验通过',
    RAW_INVALID:'原包校验异常',NPCAP_CAPTURE:'监视到发送',PCAP_IMPORT_CAPTURE:'抓包文件',LOCAL_SEND_RESULT:'本系统发令',OBSERVED:'监视到发送'};

  let type='wide',settings=null,page=1,cursor='',next='',previous=[],generation=0,optionsGeneration=0,lastOptions=-1;
  let curveOptions={},loading=false,exporting=false,configBusy=false,statusBusy=false,timeEdited=false,controller=null,utcAt=Date.now(),clockAt=performance.now();
  function updateClock(info){
    const now=Date.parse(info.serverNowUtc||'');if(Number.isFinite(now)){utcAt=now;clockAt=performance.now();}
  }
  function now(){return utcAt+performance.now()-clockAt;}
  function inputTime(utc){return new Date(utc+8*3600000).toISOString().slice(0,23);}
  function time(value){return String(value||'—').replace('T',' ').replace(/(?:Z|[+-]\d{2}:\d{2})$/,'');}
  function legacy(){return h('history-legacy').checked;}
  function allTime(){return h('history-all-time').checked;}
  function clearPage(){
    controller?.abort();controller=null;generation++;loading=false;cursor=next='';page=1;previous=[];
    h('history-table-head').replaceChildren();h('history-table-rows').replaceChildren();h('history-page-label').textContent='';
  }
  function setInputs(){
    h('history-start').disabled=h('history-end').disabled=allTime();
    h('history-start').required=h('history-end').required=!allTime();
  }
  function resetFilters(){
    clearPage();timeEdited=false;h('history-all-time').checked=false;setInputs();
    h('history-start').value=inputTime(now()-3600000);h('history-end').value=inputTime(now());chooser.reset();
  }
  function controls(){
    h('history-search').disabled=loading;h('history-prev').disabled=loading||previous.length===0;
    h('history-next').disabled=loading||!next;h('history-export').disabled=exporting;
    h('history-export').textContent=type==='wide'?'导出参数历史Excel':'导出筛选结果CSV';
    for(const button of h('history-types').querySelectorAll('button')){
      const active=button.dataset.type===type;button.classList.toggle('active',active);button.setAttribute('aria-pressed',String(active));
    }
    for(const input of configView.querySelectorAll('input,button'))input.disabled=configBusy||!app.user?.admin;
    chooser.setType(type);
  }
  for(const [key,label] of types){
    const button=element('button','button',label);button.type='button';button.dataset.type=key;
    button.addEventListener('click',()=>{clearPage();type=key;controls();search();});
    h('history-types').append(button);
  }
  chooser.mount(h('history-filters'),()=>{clearPage();controls();});
  resetFilters();
  function values(){
    return {type,legacy:legacy(),allTime:allTime(),start:h('history-start').value,end:h('history-end').value,...chooser.values()};
  }
  async function loadOptions(){
    const expected=++optionsGeneration,isLegacy=legacy();
    h('history-options-refresh').disabled=true;
    try{
      const data=await api('history/options'+(isLegacy?'?legacy=true':''));
      if(expected!==optionsGeneration)return;
      updateClock(data);chooser.update(data);curveOptions=data;lastOptions=data.definitionGeneration;
      if(!timeEdited&&!allTime()){h('history-start').value=inputTime(now()-3600000);h('history-end').value=inputTime(now());}
    }catch(error){if(expected===optionsGeneration)h('history-query-error').textContent=error.message;}
    finally{if(expected===optionsGeneration)h('history-options-refresh').disabled=false;}
  }
  async function status(){
    if(statusBusy||!app.user)return;
    statusBusy=true;
    try{
      const state=await api('history/status');
      const size=(Number(state.compactBytes||0)/1048576).toFixed(2);
      const message=(state.enabled?'历史采集已启用':'历史采集未启用')+' · 本机历史库 '+size+' MiB · 待写入 '+state.queued+' 条'+(state.pending?' · 配置待生效':'');
      for(const id of ['history-status','history-config-status'])h(id).textContent=message;
      h('history-storage-error').textContent=[state.archiveError,state.lowSpace?'历史盘可用空间偏低':''].filter(Boolean).join('\n');
      if(state.archiveError&&app.view==='history-config')h('history-config-error').textContent=state.archiveError;
      const wasLegacy=legacy();
      h('history-legacy-choice').classList.toggle('hidden',!state.databaseEnabled);
      if(!state.databaseEnabled)h('history-legacy').checked=false;
      if(app.view==='history'&&(wasLegacy!==legacy()||(!legacy()&&state.parameterDefinitionsRevision!==lastOptions&&!h('history-options-refresh').disabled)))loadOptions();
    }catch(error){h('history-storage-error').textContent=error.message;}
    finally{statusBusy=false;}
  }
  function render(result){
    const cells=type==='wide'?[['time','时间'],['sourceIP','来源 IP'],...(result.columns||[]).map(column=>[column.key,column.label])]:
      type==='packets'?packetColumns:commandColumns;
    const withDetail=type!=='wide',head=element('tr'),append=document.createDocumentFragment();
    for(const [key,title] of cells)head.append(element('th',key==='time'?'history-time-cell':'',title));
    if(withDetail)head.append(element('th','','操作'));
    h('history-table-head').replaceChildren(head);
    for(const row of result.rows){
      const tr=element('tr');tr.dataset.historyId=row.id;
      for(const [key] of cells){
        const raw=row[key]??row.values?.[key]?.value;
        let shown=raw??'—';
        if(key==='time')shown=time(raw);
        else if(Array.isArray(raw))shown=raw.join('、');
        else if(key==='status'||key==='evidence')shown=labels[raw]??shown;
        tr.append(element('td',key==='time'?'history-time-cell mono small-text':'small-text',String(shown)));
      }
      if(withDetail){
        const td=element('td'),button=element('button','text-button','查看详情');button.type='button';
        button.addEventListener('click',()=>showDetail(row.id));td.append(button);tr.append(td);
      }
      append.append(tr);
    }
    if(!result.rows.length){
      const tr=element('tr'),td=element('td','muted','没有符合条件的历史记录');td.colSpan=cells.length+(withDetail?1:0);
      tr.append(td);append.append(tr);
    }
    h('history-table-rows').replaceChildren(append);
    h('history-page-label').textContent='第 '+page+' 页 · 本页 '+result.rows.length+' 条';
  }
  async function search(refreshEnd=false){
    if(!app.user||!h('history-query-form').reportValidity())return;
    if(refreshEnd&&!timeEdited&&!allTime())h('history-end').value=inputTime(now());
    controller?.abort();const request=controller=new AbortController(),token=++generation;
    loading=true;controls();h('history-query-error').textContent='';
    try{
      const started=performance.now();
      const response=await fetch('/api/history/query',{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-Token':app.user.csrf},
        body:JSON.stringify({...values(),cursor,size:100}),signal:request.signal});
      const result=await response.json();
      if(token!==generation)return;if(!response.ok)throw Error(result.error||'查询失败');
      updateClock(result);next=result.cursor||'';render(result);
      h('history-query-summary').textContent='时间从早到晚 · '+Math.round(performance.now()-started)+' ms';
    }catch(error){if(token===generation&&error.name!=='AbortError')h('history-query-error').textContent=error.message;}
    finally{if(token===generation){loading=false;controller=null;controls();}}
  }
  async function showDetail(id){
    detail.showModal();const token=generation;
    for(const key of ['time','error'])h('history-detail-'+key).textContent='';
    for(const key of ['spp','udp','record'])h('history-detail-'+key+'-field').classList.add('hidden');
    try{
      const result=await api('history/detail?id='+encodeURIComponent(id));
      if(token!==generation||!detail.open)return;
      h('history-detail-time').textContent=time(result.time)+' · '+(result.eventTimeSource||'服务器记录时间');
      h('history-detail-spp').value=result.sppHex||'';h('history-detail-udp').value=result.udpHex||'';
      h('history-detail-json').value=result.recordJson||'';
      h('history-detail-spp-field').classList.toggle('hidden',!result.sppHex);
      h('history-detail-udp-field').classList.toggle('hidden',!result.udpHex);
      h('history-detail-record-field').classList.toggle('hidden',!result.recordJson);
    }catch(error){h('history-detail-error').textContent=error.message;}
  }
  async function exportRows(){
    if(exporting||!h('history-query-form').reportValidity())return;
    exporting=true;controls();
    try{
      const result=await api('history/export-ticket',values());
      if(!/^\/api\/history\/export\.(?:csv|xlsx)\?/.test(result.url))throw Error('导出地址无效');
      const link=element('a');link.href=result.url;link.download=type==='wide'?'parameter-history.xlsx':'history-'+type+'.csv';
      document.body.append(link);link.click();link.remove();
    }catch(error){h('history-query-error').textContent=error.message;}
    finally{exporting=false;controls();}
  }
  async function loadConfig(){
    if(!app.user?.admin){h('history-config-access').textContent='存储配置由管理员管理。';controls();return;}
    try{
      settings=await api('history/config');
      h('history-directory').value=settings.ArchiveDirectory;h('history-flush').value=settings.FlushMilliseconds;h('history-archive-enabled').checked=settings.ArchiveEnabled;
      h('history-db-enabled').checked=settings.DatabaseEnabled;h('history-db-host').value=settings.Host;h('history-db-port').value=settings.Port;
      h('history-db-name').value=settings.Database;h('history-db-user').value=settings.Username;
      h('history-db-password').value='';h('history-db-password').placeholder=settings.hasPassword?'留空保留已保存密码':'填写旧库密码';
    }catch(error){h('history-config-error').textContent=error.message;}
    controls();
  }
  h('history-config-form').addEventListener('submit',async event=>{
    event.preventDefault();if(!settings||configBusy)return;configBusy=true;controls();h('history-config-error').textContent='';
    try{
      const configuration={ArchiveDirectory:h('history-directory').value.trim(),FlushMilliseconds:Number(h('history-flush').value),
        ArchiveEnabled:h('history-archive-enabled').checked,DatabaseEnabled:h('history-db-enabled').checked,
        Host:h('history-db-host').value.trim(),Port:Number(h('history-db-port').value),
        Database:h('history-db-name').value.trim(),Username:h('history-db-user').value.trim()};
      const password=h('history-db-password').value;
      const result=await api('history/config',{revision:settings.Revision,configuration,...(password?{password}:{})});
      await loadConfig();await status();toast(result.pending?'历史存储设置待生效':'历史存储设置已保存');
    }catch(error){h('history-config-error').textContent=error.message;}
    finally{configBusy=false;controls();}
  });
  h('history-test-connection').addEventListener('click',async()=>{
    h('history-config-error').textContent='';
    try{await api('history/test',{});toast('旧数据库连接正常');}catch(error){h('history-config-error').textContent=error.message;}
  });
  h('history-config-reload').addEventListener('click',loadConfig);
  h('history-query-form').addEventListener('submit',event=>{event.preventDefault();clearPage();search(true);});
  h('history-options-refresh').addEventListener('click',loadOptions);
  h('history-reset').addEventListener('click',()=>{resetFilters();controls();search();});
  h('history-all-time').addEventListener('change',()=>{setInputs();clearPage();controls();});
  h('history-legacy').addEventListener('change',()=>{resetFilters();chooser.update({});controls();loadOptions();search();});
  for(const id of ['history-start','history-end'])h(id).addEventListener('input',()=>{timeEdited=true;clearPage();controls();});
  h('history-prev').addEventListener('click',()=>{cursor=previous.pop()||'';page--;search();});
  h('history-next').addEventListener('click',()=>{previous.push(cursor);cursor=next;page++;search();});
  h('history-curve-open').addEventListener('click',()=>window.HistoryCurveUI.open({
    parameters:curveOptions.parameters||[],sources:curveOptions.sources||[],legacy:legacy(),
    start:h('history-start').value,end:h('history-end').value,selected:chooser.values().parameter
  }));
  h('history-export').addEventListener('click',exportRows);
  h('history-detail-close').addEventListener('click',()=>detail.close());
  async function load(){
    if(app.view==='history-config'){await Promise.allSettled([status(),loadConfig()]);return;}
    await Promise.allSettled([status(),loadOptions()]);controls();
  }
  function reset(){
    optionsGeneration++;settings=null;h('history-legacy').checked=false;h('history-db-password').value='';
    chooser.update({});curveOptions={};window.HistoryCurveUI.close();detail.close();resetFilters();controls();
  }
  setInterval(()=>{if(app.user&&['history','history-config'].includes(app.view))status();},2500);
  controls();return{load,reset};
})();
