'use strict';
// Fixed-size browser buffer for the live charts in the current viewport.
class TrendSeries {
  static capacity = 1000;

  constructor(){
    this.values=new Float64Array(TrendSeries.capacity);
    this.next=0;this.count=0;this.revision=0;
    this.constantTail=0;this.lastValue=undefined;
  }

  append(values){
    let changed=this.constantTail<TrendSeries.capacity;
    for(const value of values){
      if(value===this.lastValue)this.constantTail=Math.min(TrendSeries.capacity,this.constantTail+1);
      else{this.constantTail=1;this.lastValue=value;changed=true;}
      this.values[this.next]=value;
      this.next=(this.next+1)%TrendSeries.capacity;
    }
    this.count=Math.min(TrendSeries.capacity,this.count+values.length);
    if(changed&&values.length)this.revision++;
  }

  at(index){return this.values[(this.next+TrendSeries.capacity-this.count+index)%TrendSeries.capacity];}

  summary(pixelColumns){
    const count=this.count,columns=Math.min(count,pixelColumns);
    const points=[],values=this.values,capacity=values.length;
    let low=Infinity,high=-Infinity,start=0,slot=this.next-count;
    if(slot<0)slot+=capacity;
    for(let i=0;i<columns;i++){
      start=Math.floor(i*count/columns);
      const end=Math.floor((i+1)*count/columns);
      let minAt=start,maxAt=start,min=values[slot],max=min;
      if(++slot===capacity)slot=0;
      for(let j=start+1;j<end;j++){
        const value=values[slot];
        if(++slot===capacity)slot=0;
        if(value<min){min=value;minAt=j;}
        if(value>max){max=value;maxAt=j;}
      }
      low=Math.min(low,min);high=Math.max(high,max);
      if(i===0&&start!==minAt&&start!==maxAt)points.push(start);
      points.push(Math.min(minAt,maxAt));
      if(minAt!==maxAt)points.push(Math.max(minAt,maxAt));
      if(i===columns-1&&end-1!==minAt&&end-1!==maxAt)points.push(end-1);
    }
    return{points,low,high};
  }

  static apply(series,updates,reset){
    if(reset)series.clear();
    for(const {id,replace,values} of updates||[]){
      if(replace)series.delete(id);
      if(!values.length)continue;
      let buffer=series.get(id);
      if(!buffer){buffer=new TrendSeries();series.set(id,buffer);}
      buffer.append(values);
    }
  }

}
