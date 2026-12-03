'use strict';
window.HistoryCurveUI=(()=>{
  const panel=element('section','section-pad history-curve-content hidden');
  panel.setAttribute('aria-label','曲线绘制');
  panel.innerHTML=`
      <form id="history-curve-form">
        <div id="history-curve-axis-browser" class="rule-toolbar hidden">
          <input id="history-curve-axis-search" type="search" aria-label="筛选 X 轴选项" placeholder="搜索 X 轴参数名称或代号" autocomplete="off">
          <button id="history-curve-axis-prev" class="button small" type="button">上一组</button>
          <button id="history-curve-axis-next" class="button small" type="button">下一组</button>
          <span id="history-curve-axis-count" class="muted small-text"></span>
        </div>
        <div class="history-curve-inputs">
          <label>X 轴<select id="history-curve-x"></select></label>
          <div class="history-curve-y-control"><span>Y 轴</span>
            <button id="history-curve-y" class="button" type="button" aria-haspopup="dialog">选择 Y 参数</button>
          </div>
          <label id="history-curve-tolerance-field" class="hidden">配对允许时间差（毫秒）<input id="history-curve-tolerance" type="number" min="0" max="60000" step="1" value="80" required></label>
          <label>图形<select id="history-curve-style"><option value="line">折线</option><option value="scatter">散点</option></select></label>
        </div>
        <div class="rule-toolbar"><button id="history-curve-plot" type="submit" class="button primary">绘制</button>
          <button id="history-curve-cancel" class="button hidden" type="button">取消等待</button>
          <span id="history-curve-summary" class="muted" role="status"></span></div>
        <p id="history-curve-error" class="form-error" role="alert"></p>
      </form>
      <ul id="history-curve-legend" class="history-curve-legend hidden" aria-label="曲线图例"></ul>
      <div id="history-curve-plot-area" class="history-curve-plot hidden">
        <canvas id="history-curve-canvas" tabindex="0" aria-label="历史参数图，点击采样点固定读数"></canvas>
        <div id="history-curve-tip" class="history-curve-tip hidden"></div>
        <span id="history-curve-marker" class="history-curve-marker hidden" aria-hidden="true"></span>
        <div id="history-curve-pin" class="history-curve-pin hidden" aria-live="polite">
          <button id="history-curve-pin-close" class="icon-button" type="button" aria-label="关闭固定读数">×</button>
          <div id="history-curve-pin-text"></div>
        </div>
      </div>
    `;
  const picker=element('dialog','parameter-dialog history-curve-y-dialog');
  picker.setAttribute('aria-labelledby','history-curve-y-title');
  picker.innerHTML=`<div class="dialog-heading"><h2 id="history-curve-y-title">选择 Y 轴参数</h2>
    <button id="history-curve-y-close" class="icon-button" type="button" aria-label="关闭 Y 轴参数选择">×</button></div>
    <div class="selector-toolbar">
      <input id="history-curve-y-search" class="history-curve-y-search" type="search" aria-label="搜索 Y 轴参数" placeholder="搜索参数名称或代号" autocomplete="off">
      <button id="history-curve-y-clear" class="text-button" type="button">清空</button>
    </div>
    <div id="history-curve-y-options" class="catalog-options"></div>
    <div class="history-choice-pagination"><span id="history-curve-y-page"></span>
      <button id="history-curve-y-prev" class="button small" type="button">上一页</button>
      <button id="history-curve-y-next" class="button small" type="button">下一页</button></div>
    <div class="dialog-footer"><span id="history-curve-y-count"></span><div>
      <button id="history-curve-y-cancel" class="button" type="button">取消</button>
      <button id="history-curve-y-confirm" class="button primary" type="button">确定</button></div></div>`;
  document.body.append(picker);
  const h=name=>panel.querySelector('#history-curve-'+name),pick=name=>picker.querySelector('#history-curve-y-'+name);
  const canvas=h('canvas'),context=canvas.getContext('2d'),area=h('plot-area'),tip=h('tip'),pin=h('pin'),pinText=h('pin-text'),marker=h('marker');
  const axisPageSize=160,colors=['#126690','#bf4b28','#238057','#7849a5','#ad6a13','#b63c78','#187f85','#5c6d2c','#4c57b1','#7f5240'];
  let readFilters=()=>({}),validateFilters=()=>false,pending=null,data=null,pointBuckets=[],bucketColumns=0,pinned=null,hovered=null,hoverFrame=0,pointer=null;
  let parameters=[],axisLookup=new Map(),axisPage=0,axisTimer,selectedY=new Set(),draftY=new Set(),yPage=0,yTimer;
  function color(index){return colors[index]||'hsl('+((index*137.508)%360)+' 62% 39%)';}
  function syncAxis(){
    const useParameter=!!h('x').value;
    h('tolerance-field').classList.toggle('hidden',!useParameter);
    h('tolerance').disabled=!useParameter;
  }
  function syncY(){
    h('y').disabled=!parameters.length;
    h('y').textContent=selectedY.size?'选择 Y 参数 · 已选 '+selectedY.size+' 项':'选择 Y 参数';
    h('plot').disabled=!selectedY.size;
  }
  function clearPin(){pinned=null;pin.classList.add('hidden');marker.classList.add('hidden');}
  function resetPlot(){
    data=null;lastDraw=null;pointBuckets=[];cancelHover();clearPin();
    for(const name of ['plot-area','tip','legend'])h(name).classList.add('hidden');
  }
  function invalidate(){
    pending?.abort();pending=null;resetPlot();syncY();
    h('summary').textContent='';h('error').textContent='';
    h('cancel').classList.add('hidden');
  }
  function mount(host,filters,validate){host.append(panel);readFilters=filters;validateFilters=validate;}
  function setVisible(visible){
    panel.classList.toggle('hidden',!visible);
    if(!visible){if(pending)invalidate();if(picker.open)picker.close();}
    else draw();
  }
  function matching(text){
    const term=text.trim().toLocaleLowerCase();
    return term?parameters.filter(item=>item.label.toLocaleLowerCase().includes(term)):parameters;
  }
  function renderAxisOptions(x=h('x').value){
    const matches=matching(h('axis-search').value);
    const pages=Math.max(1,Math.ceil(matches.length/axisPageSize));
    axisPage=Math.min(pages-1,Math.max(0,axisPage));
    const options=new Map(matches.slice(axisPage*axisPageSize,(axisPage+1)*axisPageSize).map(item=>[item.value,item]));
    if(x&&axisLookup.has(x)&&!options.has(x))options.set(x,axisLookup.get(x));
    h('x').replaceChildren(new Option('时间（北京时间）',''),...[...options.values()].map(item=>new Option(item.label,item.value)));
    h('x').value=axisLookup.has(x)?x:'';
    h('axis-prev').disabled=axisPage===0;h('axis-next').disabled=axisPage+1>=pages;
    h('axis-count').textContent='第 '+(axisPage+1)+' / '+pages+' 组 · '+matches.length+' 项';
  }
  function renderYOptions(){
    const matches=matching(pick('search').value),pages=Math.max(1,Math.ceil(matches.length/axisPageSize));
    yPage=Math.max(0,Math.min(yPage,pages-1));
    const fragment=document.createDocumentFragment();
    for(const item of matches.slice(yPage*axisPageSize,(yPage+1)*axisPageSize)){
      const row=element('label','catalog-option'),check=element('input');
      check.type='checkbox';check.value=item.value;check.checked=draftY.has(item.value);
      check.addEventListener('change',()=>{
        if(check.checked)draftY.add(item.value);else draftY.delete(item.value);
        pick('count').textContent='已选 '+draftY.size+' 项';
      });
      row.append(check,element('span','option-name',item.label));fragment.append(row);
    }
    if(!matches.length)fragment.append(element('p','catalog-empty muted','没有匹配的参数'));
    pick('options').replaceChildren(fragment);
    pick('count').textContent='已选 '+draftY.size+' 项';
    pick('page').textContent='第 '+(yPage+1)+' / '+pages+' 页';
    pick('prev').disabled=yPage===0;pick('next').disabled=yPage+1>=pages;
  }
  function setParameters(items){
    const next=items.map(item=>({value:item.value,label:[item.label||item.value,item.packetName].filter(Boolean).join(' · ')}));
    if(next.length===parameters.length&&next.every((item,i)=>item.value===parameters[i].value&&item.label===parameters[i].label))return;
    const x=h('x').value;
    parameters=next;axisLookup=new Map(next.map(item=>[item.value,item]));axisPage=0;
    selectedY=new Set([...selectedY].filter(value=>axisLookup.has(value)));
    if(!selectedY.size&&parameters.length)selectedY.add(parameters[0].value);
    h('axis-search').value='';
    h('axis-browser').classList.toggle('hidden',parameters.length<=axisPageSize);
    renderAxisOptions(x);
    if(picker.open){draftY=new Set([...draftY].filter(value=>axisLookup.has(value)));renderYOptions();}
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
  // For dense scatter plots, stamp subpixel-antialiased circles on one transparent layer.
  // Picking still uses the original projected coordinates of every sample.
  let dotLayer=null;
  function scatterLayer(width,height,ratio){
    if(dotLayer&&dotLayer.width===width&&dotLayer.height===height&&dotLayer.ratio===ratio){
      dotLayer.clear();return dotLayer;
    }
    const layer=document.createElement('canvas');
    layer.width=width;layer.height=height;
    const ctx=layer.getContext('2d'),image=ctx.createImageData(width,height),rgba=image.data;
    const size=2*Math.ceil(2.6*ratio+1)+1,half=(size-1)/2,phases=4;
    const stamp=document.createElement('canvas');
    stamp.width=stamp.height=size;
    const brush=stamp.getContext('2d',{willReadFrequently:true});
    const masks=[];
    for(let y=0;y<phases;y++)for(let x=0;x<phases;x++){
      brush.clearRect(0,0,size,size);brush.beginPath();brush.arc(half+x/phases,half+y/phases,2.6*ratio,0,2*Math.PI);brush.fill();
      const alpha=brush.getImageData(0,0,size,size).data,mask=[];
      for(let p=0;p<size*size;p++)if(alpha[p*4+3])
        mask.push(((Math.floor(p/size)-half)*width+p%size-half)*4,alpha[p*4+3]);
      masks.push(mask);
    }
    let red,green,blue;
    return dotLayer={width,height,ratio,
      clear(){rgba.fill(0);},
      color(css){brush.fillStyle=css;brush.fillRect(0,0,1,1);[red,green,blue]=brush.getImageData(0,0,1,1).data;},
      dot(x,y){
        const qx=Math.round(x*ratio*phases),qy=Math.round(y*ratio*phases);
        const base=(Math.floor(qy/phases)*width+Math.floor(qx/phases))*4;
        const mask=masks[(qy%phases)*phases+qx%phases];
        for(let i=0;i<mask.length;i+=2){
          const p=base+mask[i],a=mask[i+1],old=rgba[p+3];
          if(a===255||old===0){
            rgba[p]=red;rgba[p+1]=green;rgba[p+2]=blue;rgba[p+3]=a;
          }else{
            const keep=old*(1-a/255),total=a+keep;
            rgba[p]=(red*a+rgba[p]*keep)/total;
            rgba[p+1]=(green*a+rgba[p+1]*keep)/total;
            rgba[p+2]=(blue*a+rgba[p+2]*keep)/total;
            rgba[p+3]=total;
          }
        }
      },
      paint(){ctx.putImageData(image,0,0);context.drawImage(layer,0,0,width/ratio,height/ratio);}
    };
  }
  let lastDraw=null;
  function draw(){
    if(!data||panel.classList.contains('hidden'))return;
    const width=area.clientWidth,height=area.clientHeight,ratio=window.devicePixelRatio||1;
    if(width<1||height<1)return;
    const style=h('style').value;
    if(lastDraw&&lastDraw.data===data&&lastDraw.width===width&&lastDraw.height===height&&lastDraw.ratio===ratio&&lastDraw.style===style)return;
    lastDraw={data,width,height,ratio,style};
    const pixelWidth=Math.round(width*ratio),pixelHeight=Math.round(height*ratio);
    if(canvas.width!==pixelWidth||canvas.height!==pixelHeight){canvas.width=pixelWidth;canvas.height=pixelHeight;}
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
    bucketColumns=Math.ceil(width/24)+1;
    pointBuckets=[];cancelHover();
    let pinnedAt=null;
    context.save();context.beginPath();context.rect(left-4,top-4,widthPlot+8,heightPlot+8);context.clip();
    const line=style==='line';
    const raster=!line && data.series.reduce((sum,item)=>sum+item.points.length,0)>=3000 && pixelWidth*pixelHeight<=4000000 &&
      ratio<=3 && width>=160 && height>=100 ? scatterLayer(pixelWidth,pixelHeight,ratio):null;
    for(const series of data.series){
      const drawLine=line&&series.points.length>1,drawDots=!line||series.points.length<=60;
      context.strokeStyle=series.color;context.fillStyle=series.color;context.lineWidth=1.6;
      if(raster)raster.color(series.color);
      const path=drawLine?new Path2D():null,dots=drawDots&&!raster?new Path2D():null;
      for(let i=0;i<series.points.length;i++){
        const point=series.points[i],px=left+xAxis.ratio(point.x)*widthPlot,py=bottom-yAxis.ratio(point.y)*heightPlot;
        const item={series,point,px,py,order:i};
        if(pinned?.point===point)pinnedAt=item;
        const key=Math.floor(py/24)*bucketColumns+Math.floor(px/24);
        const bucket=pointBuckets[key]||(pointBuckets[key]=[]);
        bucket.push(item);
        if(path){if(i===0)path.moveTo(px,py);else path.lineTo(px,py);}
        if(raster)raster.dot(px,py);
        if(dots){dots.moveTo(px+2.6,py);dots.arc(px,py,2.6,0,2*Math.PI);}
      }
      if(path)context.stroke(path);
      if(dots)context.fill(dots);
    }
    if(raster)raster.paint();
    context.restore();
    context.fillStyle='#224963';context.textAlign='center';context.fillText(data.xLabel,left+widthPlot/2,height-11,widthPlot);
    context.textAlign='left';context.fillText(data.yLabel,left,11,widthPlot);
    tip.classList.add('hidden');
    if(pinnedAt)showPin(pinnedAt);
  }
  function readout(item){
    const {point}=item;
    const [date,time]=point.time.replace(/\+08:00$/,'').split('T');
    return ['X  '+(data.timeAxis?time:point.xValue),'Y  '+point.yValue,date,time.slice(0,8)].join('\n');
  }
  function place(box,x,y){
    const gap=12;
    const w=box.offsetWidth,h=box.offsetHeight,right=area.clientWidth-6,bottom=area.clientHeight-6;
    const left=x+gap+w>right?x-gap-w:x+gap,top=y+gap+h>bottom?y-gap-h:y+gap;
    box.style.left=Math.max(6,Math.min(left,right-w))+'px';
    box.style.top=Math.max(6,Math.min(top,bottom-h))+'px';
  }
  function showPin(item){
    cancelHover();pinned=item;pinText.textContent=readout(item);
    pin.style.setProperty('--series-color',item.series.color);
    marker.style.setProperty('--series-color',item.series.color);
    marker.style.left=item.px+'px';marker.style.top=item.py+'px';
    for(const node of [marker,pin])node.classList.remove('hidden');
    tip.classList.add('hidden');place(pin,item.px,item.py);
  }
  function nearest(event){
    const rect=canvas.getBoundingClientRect(),x=event.clientX-rect.left-canvas.clientLeft,y=event.clientY-rect.top-canvas.clientTop;
    let best=null,distance=18*18;
    for(let bx=Math.max(0,Math.floor((x-18)/24));bx<bucketColumns&&bx<=Math.floor((x+18)/24);bx++)
      for(let by=Math.floor((y-18)/24);by<=Math.floor((y+18)/24);by++){
        const bucket=pointBuckets[by*bucketColumns+bx];
        if(!bucket)continue;
        for(const item of bucket){
          const value=(item.px-x)**2+(item.py-y)**2;
          if(value<distance||(best&&value===distance&&(item.series.index<best.series.index||
              (item.series===best.series&&item.order<best.order)))){best=item;distance=value;}
        }
      }
    return best;
  }
  function cancelHover(){
    if(hoverFrame)cancelAnimationFrame(hoverFrame);
    hoverFrame=0;pointer=null;hovered=null;tip.classList.add('hidden');
  }
  function updateHover(){
    hoverFrame=0;
    if(!pointer||pinned)return;
    const item=nearest(pointer);
    if(item===hovered)return;
    hovered=item;
    if(!item){tip.classList.add('hidden');return;}
    tip.textContent=readout(item);tip.classList.remove('hidden');place(tip,item.px,item.py);
  }
  canvas.addEventListener('pointermove',event=>{
    if(pinned)return;
    pointer=event;
    if(!hoverFrame)hoverFrame=requestAnimationFrame(updateHover);
  });
  canvas.addEventListener('pointerleave',cancelHover);
  canvas.addEventListener('click',event=>{const item=nearest(event);if(item)showPin(item);});
  h('pin-close').addEventListener('click',clearPin);
  panel.addEventListener('keydown',event=>{if(event.key==='Escape'&&pinned){clearPin();event.preventDefault();}});
  h('y').addEventListener('click',()=>{
    draftY=new Set(selectedY);pick('search').value='';yPage=0;renderYOptions();
    picker.showModal();pick('search').focus();
  });
  for(const key of ['close','cancel'])pick(key).addEventListener('click',()=>picker.close());
  picker.addEventListener('close',()=>clearTimeout(yTimer));
  pick('search').addEventListener('input',()=>{clearTimeout(yTimer);yTimer=setTimeout(()=>{yPage=0;renderYOptions();},120);});
  pick('prev').addEventListener('click',()=>{yPage--;renderYOptions();});
  pick('next').addEventListener('click',()=>{yPage++;renderYOptions();});
  pick('clear').addEventListener('click',()=>{draftY.clear();renderYOptions();});
  pick('confirm').addEventListener('click',()=>{
    selectedY=new Set([...draftY].filter(value=>axisLookup.has(value)));picker.close();invalidate();
  });
  function renderLegend(series){
    const fragment=document.createDocumentFragment();
    for(const item of series){
      const line=element('li','history-curve-legend-entry'),swatch=element('span','history-curve-swatch');
      swatch.style.backgroundColor=item.color;
      line.append(swatch,element('span','',item.label+(item.points.length?'':' · 无数据')));
      line.title=item.label;fragment.append(line);
    }
    h('legend').replaceChildren(fragment);h('legend').classList.remove('hidden');
  }
  h('x').addEventListener('change',()=>{syncAxis();h('style').value=h('x').value?'scatter':'line';});
  for(const key of ['x','tolerance'])h(key).addEventListener('change',invalidate);
  h('style').addEventListener('change',draw);
  h('axis-search').addEventListener('input',()=>{clearTimeout(axisTimer);axisTimer=setTimeout(()=>{axisPage=0;renderAxisOptions();},120);});
  h('axis-prev').addEventListener('click',()=>{axisPage--;renderAxisOptions();});
  h('axis-next').addEventListener('click',()=>{axisPage++;renderAxisOptions();});
  h('cancel').addEventListener('click',()=>pending?.abort());
  new ResizeObserver(draw).observe(area);
  h('form').addEventListener('submit',async event=>{
    event.preventDefault();
    if(!app.user||!selectedY.size||!validateFilters()||!h('form').reportValidity())return;
    pending?.abort();const request=pending=new AbortController();
    const x=h('x').value,y=[...selectedY],xLabel=h('x').selectedOptions[0]?.textContent||'';
    const names=new Map(y.map(value=>[value,axisLookup.get(value)?.label||value]));
    resetPlot();h('error').textContent='';h('summary').textContent='正在查询参数…';h('plot').disabled=true;h('cancel').classList.remove('hidden');
    try{
      const result=await HistoryRequests.json('curve',{controller:request,timeout:38000,
        body:{...readFilters(),type:'wide',x,y,toleranceMs:x?Number(h('tolerance').value):0}});
      if(pending!==request)return;
      const series=result.series.map((item,index)=>({...item,index,label:names.get(item.parameter)||item.parameter,color:color(index)}));
      const count=series.reduce((total,item)=>total+item.points.length,0);
      if(!count){
        h('summary').textContent=result.unmatched?'没有满足时间差的采样点（未配对 '+result.unmatched+' 个）':'这个时间范围内没有可绘图的有效数值。';
        return;
      }
      data={...result,series,xLabel,yLabel:series.length===1?series[0].label:'Y 参数值',timeAxis:!x};
      h('summary').textContent=(series.length>1?series.length+' 条曲线 · ':'')+'匹配 '+result.matched+' 点'+
        (result.unmatched?' · 未配对 '+result.unmatched+' 点':'')+(result.downsampled?' · 显示 '+count+' 点，保留极值':'');
      renderLegend(series);area.classList.remove('hidden');draw();
    }catch(error){
      if(pending===request){
        h('summary').textContent=error.name==='AbortError'?'已取消等待':'';
        if(error.name!=='AbortError')h('error').textContent=error.message;
      }
    }finally{if(pending===request){pending=null;syncY();h('cancel').classList.add('hidden');}}
  });
  function reset(){dotLayer=null;if(picker.open)picker.close();invalidate();setParameters([]);h('style').value='line';h('tolerance').value='80';}
  renderAxisOptions();syncAxis();invalidate();
  return{mount,setVisible,setParameters,invalidate,reset,submit:()=>h('form').requestSubmit()};
})();
