'use strict';
window.HistoryCurveUI=(()=>{
  const panel=element('section','section-pad history-curve-content hidden');
  panel.setAttribute('aria-label','曲线绘制');
  panel.innerHTML=`
      <form id="history-curve-form">
        <div id="history-curve-axis-browser" class="rule-toolbar hidden">
          <input id="history-curve-axis-search" type="search" aria-label="筛选坐标轴选项" placeholder="搜索轴参数名称或代号" autocomplete="off">
          <button id="history-curve-axis-prev" class="button small" type="button">上一组</button>
          <button id="history-curve-axis-next" class="button small" type="button">下一组</button>
          <span id="history-curve-axis-count" class="muted small-text"></span>
        </div>
        <div class="history-curve-inputs">
          <label>X 轴<select id="history-curve-x"></select></label>
          <label>Y 轴<select id="history-curve-y" required></select></label>
          <label id="history-curve-tolerance-field" class="hidden">配对允许时间差（毫秒）<input id="history-curve-tolerance" type="number" min="0" max="60000" step="1" value="80" required></label>
          <label>图形<select id="history-curve-style"><option value="line">折线</option><option value="scatter">散点</option></select></label>
        </div>
        <div class="rule-toolbar"><button id="history-curve-plot" type="submit" class="button primary">绘制</button>
          <button id="history-curve-cancel" class="button hidden" type="button">取消等待</button>
          <span id="history-curve-summary" class="muted" role="status"></span></div>
        <p id="history-curve-error" class="form-error" role="alert"></p>
      </form>
      <div id="history-curve-plot-area" class="history-curve-plot hidden">
        <canvas id="history-curve-canvas" aria-label="历史参数图"></canvas>
        <div id="history-curve-tip" class="history-curve-tip hidden"></div>
      </div>
    `;
  const h=name=>panel.querySelector('#history-curve-'+name);
  const canvas=h('canvas'),context=canvas.getContext('2d'),area=h('plot-area'),tip=h('tip');
  const axisPageSize=160;
  let readFilters=()=>({}),validateFilters=()=>false,pending=null,data=null,pointsOnScreen=[];
  let parameters=[],axisLookup=new Map(),axisPage=0,axisTimer;
  function label(id){return h(id).selectedOptions[0]?.textContent||'';}
  function syncAxis(){
    const useParameter=!!h('x').value;
    h('tolerance-field').classList.toggle('hidden',!useParameter);
    h('tolerance').disabled=!useParameter;
  }
  function resetPlot(){data=null;pointsOnScreen=[];area.classList.add('hidden');tip.classList.add('hidden');}
  function invalidate(){
    pending?.abort();pending=null;resetPlot();
    h('summary').textContent='';h('error').textContent='';
    h('plot').disabled=!h('y').value;h('cancel').classList.add('hidden');
  }
  function mount(host,filters,validate){host.append(panel);readFilters=filters;validateFilters=validate;}
  function setVisible(visible){
    panel.classList.toggle('hidden',!visible);
    if(!visible&&pending)invalidate();
    if(visible)draw();
  }
  function renderAxisOptions(x=h('x').value,y=h('y').value){
    const term=h('axis-search').value.trim().toLocaleLowerCase();
    const matches=term?parameters.filter(item=>item.label.toLocaleLowerCase().includes(term)):parameters;
    const pages=Math.max(1,Math.ceil(matches.length/axisPageSize));
    axisPage=Math.min(pages-1,Math.max(0,axisPage));
    const options=new Map(matches.slice(axisPage*axisPageSize,(axisPage+1)*axisPageSize).map(item=>[item.value,item]));
    for(const value of [x,y])if(value&&axisLookup.has(value)&&!options.has(value))options.set(value,axisLookup.get(value));
    for(const [key,empty] of [['x','时间（北京时间）'],['y','请选择参数']]){
      h(key).replaceChildren(new Option(empty,''),...[...options.values()].map(item=>new Option(item.label,item.value)));
    }
    h('x').value=axisLookup.has(x)?x:'';
    h('y').value=axisLookup.has(y)?y:'';
    h('axis-prev').disabled=axisPage===0;h('axis-next').disabled=axisPage+1>=pages;
    h('axis-count').textContent='第 '+(axisPage+1)+' / '+pages+' 组 · '+matches.length+' 项';
  }
  function setParameters(items){
    const next=items.map(item=>({value:item.value,label:[item.label||item.value,item.packetName].filter(Boolean).join(' · ')}));
    if(next.length===parameters.length&&next.every((item,i)=>item.value===parameters[i].value&&item.label===parameters[i].label))return;
    const x=h('x').value,y=h('y').value;
    parameters=next;axisLookup=new Map(next.map(item=>[item.value,item]));axisPage=0;
    h('axis-search').value='';
    h('axis-browser').classList.toggle('hidden',parameters.length<=axisPageSize);
    renderAxisOptions(x,axisLookup.has(y)?y:parameters[0]?.value||'');
    if(x&&!h('x').value)h('style').value='line';
    syncAxis();invalidate();
    if(!parameters.length)h('summary').textContent='当前筛选范围内没有可选的历史参数。';
  }
  function fmtNumber(value){
    if(value===0)return '0';
    if(Math.abs(value)>=1e6||Math.abs(value)<0.001)return value.toExponential(3);
    return String(Number(value.toPrecision(5)));
  }
  function fmtTime(ms,span){
    const value=new Date(ms+8*3600000).toISOString().replace('T',' ');
    return span>=86400000?value.slice(5,16):span<10000?value.slice(11,23):value.slice(11,19);
  }
  function axis(minimum,maximum,isTime){
    // Normalize first so subtraction remains finite for large, opposite engineering values.
    const magnitude=Math.max(1,Math.abs(minimum),Math.abs(maximum));
    let low=minimum/magnitude,high=maximum/magnitude;
    if(low===high){
      const gap=isTime?500/magnitude:(Math.abs(low)||1)*0.05;
      low-=gap;high+=gap;
    }
    const span=high-low;
    return {ratio:value=>(value/magnitude-low)/span,value:part=>Math.max(-Number.MAX_VALUE,Math.min(Number.MAX_VALUE,(low+part*span)*magnitude))};
  }
  function draw(){
    if(!data||!data.points.length||panel.classList.contains('hidden'))return;
    const width=area.clientWidth,height=area.clientHeight,ratio=window.devicePixelRatio||1;
    if(width<1||height<1)return;
    canvas.width=Math.round(width*ratio);canvas.height=Math.round(height*ratio);
    context.setTransform(ratio,0,0,ratio,0,0);context.clearRect(0,0,width,height);
    const left=width<540?72:91,right=width-24,top=24,bottom=height-49;
    const xAxis=axis(data.xMinimum,data.xMaximum,data.timeAxis),yAxis=axis(data.yMinimum,data.yMaximum,false);
    const widthPlot=Math.max(1,right-left),heightPlot=Math.max(1,bottom-top);
    const xTicks=width<540?3:6,yTicks=5,timeSpan=data.xMaximum-data.xMinimum;
    context.font='12px system-ui, sans-serif';context.textBaseline='middle';context.strokeStyle='#dbe8ef';context.fillStyle='#476679';
    for(let i=0;i<=yTicks;i++){
      const part=i/yTicks,y=bottom-part*heightPlot;
      context.beginPath();context.moveTo(left,y);context.lineTo(right,y);context.stroke();
      context.textAlign='right';context.fillText(fmtNumber(yAxis.value(part)),left-9,y);
    }
    for(let i=0;i<=xTicks;i++){
      const part=i/xTicks,x=left+part*widthPlot;
      context.beginPath();context.moveTo(x,top);context.lineTo(x,bottom);context.stroke();
      const value=xAxis.value(part);
      context.textAlign=i===xTicks?'right':i===0?'left':'center';
      context.fillText(data.timeAxis?fmtTime(value,timeSpan):fmtNumber(value),x,bottom+17);
    }
    context.strokeStyle='#87a8bd';context.beginPath();context.moveTo(left,top);context.lineTo(left,bottom);context.lineTo(right,bottom);context.stroke();
    pointsOnScreen=data.points.map(point=>({point,px:left+xAxis.ratio(point.x)*widthPlot,py:bottom-yAxis.ratio(point.y)*heightPlot}));
    context.save();context.beginPath();context.rect(left-4,top-4,widthPlot+8,heightPlot+8);context.clip();
    context.strokeStyle='#126690';context.fillStyle='#126690';context.lineWidth=1.6;
    const line=h('style').value==='line';
    if(line&&pointsOnScreen.length>1){
      context.beginPath();
      for(const [index,point] of pointsOnScreen.entries()){
        if(index===0)context.moveTo(point.px,point.py);else context.lineTo(point.px,point.py);
      }
      context.stroke();
    }
    if(!line||pointsOnScreen.length<=60)for(const point of pointsOnScreen){
      context.beginPath();context.arc(point.px,point.py,2.6,0,Math.PI*2);context.fill();
    }
    context.restore();
    context.fillStyle='#224963';context.textAlign='center';context.fillText(data.xLabel,left+widthPlot/2,height-11,widthPlot);
    context.textAlign='left';context.fillText(data.yLabel,left,11,widthPlot);
    tip.classList.add('hidden');
  }
  function prettyTime(value){return String(value||'').replace('T',' ').replace(/\+08:00$/,'');}
  canvas.addEventListener('pointermove',event=>{
    const rect=canvas.getBoundingClientRect(),left=event.clientX-rect.left,top=event.clientY-rect.top;
    let nearest=null,distance=18*18;
    for(const item of pointsOnScreen){
      const next=(item.px-left)**2+(item.py-top)**2;
      if(next<distance){nearest=item.point;distance=next;}
    }
    if(!nearest){tip.classList.add('hidden');return;}
    const lines=[prettyTime(nearest.time),'Y '+nearest.yValue];
    if(!data.timeAxis)lines.push('X '+nearest.xValue+' · '+prettyTime(nearest.xTime));
    tip.textContent=lines.join('\n');tip.classList.remove('hidden');
    tip.style.left=Math.max(0,Math.min(left+12,area.clientWidth-tip.offsetWidth-8))+'px';
    tip.style.top=Math.max(0,Math.min(top+12,area.clientHeight-tip.offsetHeight-8))+'px';
  });
  canvas.addEventListener('pointerleave',()=>tip.classList.add('hidden'));
  h('x').addEventListener('change',()=>{syncAxis();h('style').value=h('x').value?'scatter':'line';});
  for(const key of ['x','y','tolerance'])h(key).addEventListener('change',invalidate);
  h('style').addEventListener('change',draw);
  h('axis-search').addEventListener('input',()=>{clearTimeout(axisTimer);axisTimer=setTimeout(()=>{axisPage=0;renderAxisOptions();},120);});
  h('axis-prev').addEventListener('click',()=>{axisPage--;renderAxisOptions();});
  h('axis-next').addEventListener('click',()=>{axisPage++;renderAxisOptions();});
  h('cancel').addEventListener('click',()=>pending?.abort());
  new ResizeObserver(draw).observe(area);
  h('form').addEventListener('submit',async event=>{
    event.preventDefault();
    if(!app.user||!validateFilters()||!h('form').reportValidity())return;
    pending?.abort();const request=pending=new AbortController();
    const x=h('x').value,y=h('y').value;
    const labels={xLabel:label('x'),yLabel:label('y')};
    resetPlot();h('error').textContent='';h('summary').textContent='正在查询参数…';h('plot').disabled=true;h('cancel').classList.remove('hidden');
    try{
      const result=await HistoryRequests.json('curve',{controller:request,timeout:38000,
        body:{...readFilters(),type:'wide',x,y,toleranceMs:x?Number(h('tolerance').value):0}});
      if(pending!==request)return;
      if(!result.points.length){
        h('summary').textContent=result.unmatched?'没有满足时间差的采样点（未配对 '+result.unmatched+' 个）':'这个时间范围内没有可绘图的有效数值。';
        return;
      }
      data={...result,...labels,timeAxis:!x};
      h('summary').textContent='匹配 '+result.matched+' 点'+(result.unmatched?' · 未配对 '+result.unmatched+' 点':'')+
        (result.downsampled?' · 显示 '+result.points.length+' 点，保留极值':'');
      area.classList.remove('hidden');draw();
    }catch(error){
      if(pending===request){
        h('summary').textContent=error.name==='AbortError'?'已取消等待':'';
        if(error.name!=='AbortError')h('error').textContent=error.message;
      }
    }finally{if(pending===request){pending=null;h('plot').disabled=false;h('cancel').classList.add('hidden');}}
  });
  function reset(){invalidate();setParameters([]);h('style').value='line';h('tolerance').value='80';}
  renderAxisOptions();syncAxis();invalidate();
  return{mount,setVisible,setParameters,invalidate,reset,submit:()=>h('form').requestSubmit()};
})();
