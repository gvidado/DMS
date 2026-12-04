'use strict';
importScripts('/history-curve-raster.js');
let layer=null;
self.onmessage=({data:{id,width,height,ratio,series}})=>{
  try{
    if(!layer||layer.width!==width||layer.height!==height||layer.ratio!==ratio)
      layer=makeScatterLayer(width,height,ratio,(w,h)=>new OffscreenCanvas(w,h));
    else layer.clear();
    for(const {color,points} of series){
      layer.color(color);
      for(let i=0;i<points.length;i+=2)layer.dot(points[i],points[i+1]);
    }
    const image=layer.paint().transferToImageBitmap();
    self.postMessage({id,image},[image]);
  }catch{
    self.postMessage({id,error:true});
  }
};
