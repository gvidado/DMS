'use strict';
// Used by the event worker for new-tab snapshots and by each page for drawing.
class TrendSeries {
  static capacity = 1000;

  constructor(){
    this.values=new Float64Array(TrendSeries.capacity);
    this.next=0;this.count=0;this.revision=0;
  }

  append(values){
    for(const value of values){
      this.values[this.next]=value;
      this.next=(this.next+1)%TrendSeries.capacity;
    }
    this.count=Math.min(TrendSeries.capacity,this.count+values.length);
    this.revision++;
  }

  at(index){return this.values[(this.next+TrendSeries.capacity-this.count+index)%TrendSeries.capacity];}
  snapshot(){return Array.from({length:this.count},(_,i)=>this.at(i));}

  summary(pixelColumns){
    const count=this.count,columns=Math.min(count,pixelColumns);
    const points=[];
    let low=Infinity,high=-Infinity;
    for(let i=0;i<columns;i++){
      const start=Math.floor(i*count/columns),end=Math.floor((i+1)*count/columns);
      let minAt=start,maxAt=start,min=this.at(start),max=min;
      for(let j=start+1;j<end;j++){
        const value=this.at(j);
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

  static seed(series){
    return Array.from(series,([id,buffer])=>({id,replace:true,values:buffer.snapshot()}));
  }
}
