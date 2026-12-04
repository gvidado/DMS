'use strict';
  // For dense scatter plots, stamp subpixel-antialiased circles on one transparent layer.
  // Picking still uses the original projected coordinates of every sample.
function makeScatterLayer(width,height,ratio,makeCanvas){
    const layer=makeCanvas(width,height);
    const ctx=layer.getContext('2d'),image=ctx.createImageData(width,height),rgba=image.data;
    const size=2*Math.ceil(2.6*ratio+1)+1,half=(size-1)/2,phases=4;
    const stamp=makeCanvas(size,size);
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
    return {width,height,ratio,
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
      paint(){ctx.putImageData(image,0,0);return layer;}
    };
  }
