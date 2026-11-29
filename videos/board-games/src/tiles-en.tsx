import React from 'react';
import {AbsoluteFill, Composition, interpolate, Sequence, spring, staticFile, useCurrentFrame, useVideoConfig} from 'remotion';
import {art, board, suggestion, type BoardTile} from './tile-fixture';

const ink = '#172126';
const cream = '#f7f2e8';
const amber = '#f3b84b';
const sage = '#9ab79b';
const muted = '#66736e';
const clamp = {extrapolateLeft:'clamp' as const, extrapolateRight:'clamp' as const};

const Fade: React.FC<{duration:number; children:React.ReactNode}> = ({duration,children}) => {
  const f=useCurrentFrame();
  return <AbsoluteFill style={{opacity:interpolate(f,[0,14,duration-14,duration],[0,1,1,0],clamp)}}>{children}</AbsoluteFill>;
};

const TileArt: React.FC<{tile:BoardTile; size:number; ghost?:boolean}> = ({tile,size,ghost=false}) => {
  const cell=art[tile.kind];
  return <div style={{width:size,height:size,position:'relative',boxSizing:'border-box',border:ghost?`4px dashed ${amber}`:'1px solid #486136',borderRadius:ghost?8:2,overflow:'hidden',boxShadow:ghost?`0 0 34px ${amber}77`:'0 1px 4px #08120a66',background:'#92b15a'}}>
    <div style={{position:'absolute',inset:0,backgroundImage:`url(${staticFile('reviewed-tile-atlas.png')})`,backgroundSize:'400% 400%',backgroundPosition:`${cell.x*100/3}% ${cell.y*100/3}%`,transform:`rotate(${tile.rot*90+(cell.extraRotation??0)}deg)`,opacity:ghost?.68:1}}/>
    {ghost&&<div style={{position:'absolute',inset:0,background:'#f3b84b22'}}/>}
  </div>;
};

const Meeple: React.FC<{color:string; left:number; top:number}> = ({color,left,top}) => <svg width="29" height="37" viewBox="0 0 29 37" style={{position:'absolute',left,top,filter:'drop-shadow(1px 3px 3px #102016aa)'}}>
  <circle cx="14.5" cy="6.5" r="5.5" fill={color} stroke="#fff5dc" strokeWidth="2"/>
  <path d="M10 14L4 22L9 25L11 21L8 34H21L18 21L20 25L25 22L19 14Z" fill={color} stroke="#fff5dc" strokeWidth="2" strokeLinejoin="round"/>
</svg>;

const BoardGrid: React.FC<{size?:number; count?:number; showSuggestion?:boolean; placeSuggestion?:boolean; showMeeples?:boolean}> = ({size=112,count=14,showSuggestion=false,placeSuggestion=false,showMeeples=true}) => {
  const f=useCurrentFrame();
  const {fps}=useVideoConfig();
  const all=board.slice(0,count);
  const visible=[...all,...(placeSuggestion?[suggestion]:[])];
  return <div style={{height:size*4,width:size*4,position:'relative',background:'#536a42',boxShadow:'0 16px 30px #08120e66',border:`7px solid #6c7954`,borderRadius:7,boxSizing:'content-box'}}>
    {Array.from({length:16},(_,i)=><div key={i} style={{position:'absolute',left:(i%4)*size,top:Math.floor(i/4)*size,width:size,height:size,boxSizing:'border-box',border:'1px solid #c7d19b42',background:'#6f87531f'}}/>)}
    {visible.map((tile,i)=>{
      const enter=spring({frame:f-i*3,fps,config:{damping:20,stiffness:110}});
      return <div key={`${tile.x},${tile.y}`} style={{position:'absolute',left:(tile.x+1)*size,top:(tile.y+2)*size,transform:`scale(${.72+enter*.28})`,opacity:enter}}><TileArt tile={tile} size={size}/></div>;
    })}
    {showSuggestion&&!placeSuggestion&&<div style={{position:'absolute',left:(suggestion.x+1)*size,top:(suggestion.y+2)*size}}><TileArt tile={suggestion} size={size} ghost/></div>}
    {showMeeples&&count>=9&&<>
      <Meeple color="#4e86df" left={size+size*.49-15} top={size*2+size*.48-18}/>
      <Meeple color="#e1745b" left={size+size*.50-15} top={size*3+size*.48-18}/>
    </>}
    <div style={{position:'absolute',right:6,bottom:5,background:'#172126b9',color:'white',fontSize:11,fontWeight:800,padding:'4px 7px',borderRadius:4}}>ILLUSTRATIVE BOARD</div>
  </div>;
};

const QR: React.FC = () => <div style={{background:'white',borderRadius:12,display:'grid',gridTemplateColumns:'repeat(13,6px)',gap:1,padding:12,width:'max-content'}}>
  {Array.from({length:169},(_,i)=>{const x=i%13,y=Math.floor(i/13);const finder=(a:number,b:number)=>x>=a&&x<a+4&&y>=b&&y<b+4&&(x===a||y===b||x===a+3||y===b+3||x===a+2&&y===b+2);const on=finder(0,0)||finder(9,0)||finder(0,9)||((x*7+y*11+x*y)%4<2&&!((x<4&&y<4)||(x>8&&y<4)||(x<4&&y>8)));return <div key={i} style={{width:6,height:6,background:on?ink:'white'}}/>})}
</div>;

const TV: React.FC<{count?:number; suggestion?:boolean; placed?:boolean; score?:boolean; qr?:boolean; scale?:number}> = ({count=14,suggestion=false,placed=false,score=false,qr=false,scale=1}) => {
  const f=useCurrentFrame();
  const boardCount=count===-1?Math.min(14,5+Math.floor(f/12)):count;
  return <div style={{width:900,height:597,transform:`scale(${scale})`,transformOrigin:'center',background:ink,borderRadius:31,padding:13,boxSizing:'border-box',boxShadow:'0 34px 75px #17212655',border:'7px solid #293a3d',position:'relative'}}>
    <div style={{height:'100%',borderRadius:17,background:'#172c2b',padding:'22px 27px',boxSizing:'border-box',overflow:'hidden'}}>
      <div style={{display:'flex',alignItems:'center',justifyContent:'space-between',color:'#f5f0e5',height:39}}><div style={{fontSize:24,fontWeight:850}}>ROADS &amp; CITIES</div><div style={{fontSize:17,color:'#d6e0cc'}}>{score?"Noah's turn · 30 tiles left":"Maya's turn · 31 tiles left"}</div></div>
      <div style={{display:'flex',gap:24,marginTop:11,alignItems:'center'}}>
        <BoardGrid size={112} count={boardCount} showSuggestion={suggestion} placeSuggestion={placed}/>
        <div style={{width:275,color:'#f8f4e8',alignSelf:'stretch'}}>
          <div style={{fontSize:15,color:'#aec5b3',fontWeight:800,letterSpacing:2}}>SCORES</div>
          {[['MAYA',14,'#f3b84b'],['NOAH',12,'#94b9eb'],['ELLA',10,'#e99480']].map(([name,points,color])=><div key={name} style={{display:'flex',alignItems:'center',borderBottom:'1px solid #5c766a',padding:'12px 0',fontSize:20}}><span style={{width:15,height:15,background:color,borderRadius:10,marginRight:11}}/>{name}<b style={{marginLeft:'auto'}}>{points}</b></div>)}
          {qr&&<div style={{marginTop:25,display:'flex',alignItems:'center',flexDirection:'column',gap:9}}><QR/><span style={{fontSize:12,color:'#adc3b1'}}>SCAN TO JOIN</span></div>}
          {!qr&&<div style={{marginTop:28,padding:'14px 16px',background:'#30483c',borderRadius:10,color:'#e2eadb',fontSize:16,lineHeight:1.35}}>{score?'Points are counted when features close.':suggestion?'Suggested placement · 0°':'Roads, cities and fields grow tile by tile.'}</div>}
        </div>
      </div>
    </div>
    <div style={{position:'absolute',bottom:-31,left:'50%',width:194,height:27,background:'#293a3d',transform:'translateX(-50%)',clipPath:'polygon(33% 0,67% 0,75% 100%,25% 100%)'}}/>
  </div>;
};

const Phone: React.FC<{mode:'join'|'tile'|'score'; tilt?:number; scale?:number; animateRotation?:boolean}> = ({mode,tilt=0,scale=1,animateRotation=false}) => {
  const f=useCurrentFrame();
  const turns=mode==='tile'&&animateRotation?Math.floor(f/39)%4:0;
  return <div style={{width:253,height:486,background:'#18262a',border:'9px solid #3b4d50',borderRadius:42,boxShadow:'0 23px 45px #17212666',transform:`rotate(${tilt}deg) scale(${scale})`,overflow:'hidden',position:'relative',boxSizing:'border-box'}}>
    <div style={{position:'absolute',top:8,left:80,width:73,height:14,background:'#071216',borderRadius:10}}/>
    <div style={{padding:'36px 15px 16px',color:'#fbf5e9'}}>
      <div style={{fontSize:13,fontWeight:850,letterSpacing:1.4,color:amber}}>PASSI TABLE</div>
      {mode==='join'&&<><div style={{fontSize:27,fontWeight:850,marginTop:23,lineHeight:1.1}}>Join the table</div><div style={{fontSize:15,color:'#b7c4ba',marginTop:15}}>Room: Friday game night</div><div style={{display:'flex',justifyContent:'center',marginTop:24}}><QR/></div><div style={{fontSize:12,color:'#b7c4ba',textAlign:'center',marginTop:15}}>Scan the shared screen</div></>}
      {mode==='tile'&&<><div style={{fontSize:16,color:'#c0d0c4',marginTop:18}}>YOUR TURN · TILE 06</div><div style={{display:'flex',justifyContent:'center',marginTop:17}}><TileArt tile={{...suggestion,rot:turns as 0|1|2|3}} size={122}/></div><div style={{fontSize:16,fontWeight:800,marginTop:19}}>Straight road</div><div style={{fontSize:15,color:'#b8cabc',marginTop:10}}>Suggested: 0° at the highlighted space</div><div style={{display:'flex',gap:9,marginTop:14}}><div style={{border:'1px solid #7c9b82',borderRadius:8,padding:'9px 10px',fontSize:13}}>↻ Rotate</div><div style={{background:amber,color:ink,borderRadius:8,padding:'9px 12px',fontSize:13,fontWeight:850}}>Place tile</div></div></>}
      {mode==='score'&&<><div style={{fontSize:16,color:'#c0d0c4',marginTop:19}}>SCOREBOARD</div><div style={{fontSize:34,fontWeight:850,marginTop:21}}>Maya <span style={{color:amber,float:'right'}}>14</span></div><div style={{borderTop:'1px solid #647c6b',marginTop:14,paddingTop:17,fontSize:16,lineHeight:2}}>Noah <b style={{float:'right'}}>12</b><br/>Ella <b style={{float:'right'}}>10</b></div><div style={{background:'#31483a',borderRadius:12,padding:13,fontSize:14,marginTop:19}}>Scores stay in sync with the shared screen.</div></>}
    </div>
    <div style={{position:'absolute',bottom:12,left:20,color:'#a7b8aa',fontSize:9}}>ANIMATED PROTOTYPE</div>
  </div>;
};

const Shell: React.FC<{step:string; eyebrow:string; title:React.ReactNode; body:string; caption:string; children:React.ReactNode}> = ({step,eyebrow,title,body,caption,children}) => {
  const f=useCurrentFrame();const {fps}=useVideoConfig();const rise=spring({frame:f,fps,config:{damping:20,stiffness:90}});
  return <AbsoluteFill style={{padding:'112px 100px 106px',boxSizing:'border-box'}}>
    <div style={{position:'absolute',top:47,left:101,fontSize:29,fontWeight:900,letterSpacing:-1}}>passi <span style={{color:'#b78228'}}>/ table</span></div>
    <div style={{position:'absolute',top:52,right:102,fontSize:17,fontWeight:850,color:'#6b756e',letterSpacing:1.5}}>ANIMATED PROTOTYPE · NOT GAMEPLAY FOOTAGE</div>
    <div style={{height:'100%',display:'flex',alignItems:'center',justifyContent:'space-between',gap:40}}>
      <div style={{maxWidth:720,transform:`translateY(${(1-rise)*38}px)`,opacity:rise}}>
        <div style={{color:'#a27324',fontSize:22,fontWeight:850,letterSpacing:3}}>{eyebrow}</div>
        <div style={{fontSize:75,lineHeight:1.06,fontWeight:900,letterSpacing:-3.4,marginTop:20}}>{title}</div>
        <div style={{fontSize:30,lineHeight:1.38,color:muted,marginTop:25}}>{body}</div>
      </div>
      <div style={{flex:'0 0 auto'}}>{children}</div>
    </div>
    <div style={{position:'absolute',bottom:39,left:101,right:101,borderTop:'2px solid #d8d0c1',paddingTop:17,display:'flex',justifyContent:'space-between',fontSize:23,fontWeight:650}}><span>{caption}</span><span style={{color:'#a27324',fontSize:19,fontWeight:900,letterSpacing:1.5}}>{step} / 06</span></div>
  </AbsoluteFill>;
};

const Hero = () => <Shell step="01" eyebrow="A NEW WAY TO GATHER" title={<>One table.<br/><span style={{color:'#b78228'}}>Every screen.</span></>} body="A tile game shared on the TV, with each player joining from a phone." caption="Passi Table brings the board and the players together.">
  <div style={{position:'relative',width:880,height:620}}><div style={{position:'absolute',left:0,top:20}}><TV scale={.91}/></div><div style={{position:'absolute',right:-6,bottom:-10}}><Phone mode="tile" scale={.72} tilt={8}/></div></div>
</Shell>;

const Join = () => <Shell step="02" eyebrow="START TOGETHER" title={<>The board<br/>belongs to everyone.</>} body="A shared screen shows the growing map. Scan to join the same table." caption="One board on TV. A place for every player.">
  <div style={{position:'relative',width:870,height:610}}><div style={{position:'absolute',left:0,top:5}}><TV count={-1} qr scale={.92}/></div><div style={{position:'absolute',right:-6,bottom:-12}}><Phone mode="join" scale={.64} tilt={7}/></div></div>
</Shell>;

const Suggest = () => <Shell step="03" eyebrow="YOUR TURN" title={<>Draw a tile.<br/><span style={{color:'#b78228'}}>Find its place.</span></>} body="Your phone shows the next tile and legal placement suggestions." caption="Road meets road. City meets city. Every edge fits.">
  <div style={{display:'flex',alignItems:'center',gap:20,marginRight:20}}><Phone mode="tile" scale={1.05} tilt={-5} animateRotation/><div style={{background:'#e9e0ce',borderRadius:18,padding:24,width:330,boxShadow:'0 17px 35px #17212622'}}><div style={{fontSize:18,fontWeight:900,color:'#93651e',letterSpacing:1}}>SUGGESTED MOVE</div><div style={{display:'flex',justifyContent:'center',margin:'25px 0'}}><TileArt tile={suggestion} size={196}/></div><div style={{fontSize:24,fontWeight:850}}>Straight road · 0°</div><div style={{fontSize:17,color:muted,marginTop:8}}>Road connects on the south edge.</div></div></div>
</Shell>;

const Place = () => {
  const f=useCurrentFrame();const placed=f>86;
  return <Shell step="04" eyebrow="PLACE WITH CONFIDENCE" title={<>Rotate. Match.<br/><span style={{color:'#b78228'}}>Place.</span></>} body="Choose a legal spot, then claim a road, city, field or abbey with a meeple." caption="The suggested road connects to the existing board.">
    <div style={{position:'relative',width:870,height:610}}><div style={{position:'absolute',left:0,top:7}}><TV suggestion={!placed} placed={placed} scale={.92}/></div><div style={{position:'absolute',right:-4,bottom:-10}}><Phone mode="tile" scale={.64} tilt={7}/></div></div>
  </Shell>;
};

const Scores = () => <Shell step="05" eyebrow="KEEP THE GAME MOVING" title={<>Scores stay<br/><span style={{color:'#b78228'}}>in sync.</span></>} body="When a feature is completed, the game counts points for the table." caption="Roads, cities and abbeys score by the game rules.">
  <div style={{position:'relative',width:870,height:610}}><div style={{position:'absolute',left:0,top:7}}><TV score placed scale={.92}/></div><div style={{position:'absolute',right:-4,bottom:-10}}><Phone mode="score" scale={.64} tilt={7}/></div></div>
</Shell>;

const Outro = () => <AbsoluteFill style={{display:'flex',alignItems:'center',justifyContent:'center',flexDirection:'column',textAlign:'center'}}>
  <div style={{position:'absolute',right:100,top:53,color:'#6b756e',fontSize:17,fontWeight:850,letterSpacing:1.5}}>ANIMATED PROTOTYPE · NOT GAMEPLAY FOOTAGE</div>
  <div style={{display:'flex',gap:4,transform:'rotate(-6deg)',boxShadow:'0 20px 36px #17212633'}}><TileArt tile={board[1]} size={102}/><TileArt tile={board[2]} size={102}/></div>
  <div style={{fontSize:99,fontWeight:950,letterSpacing:-5,marginTop:38}}>passi <span style={{color:'#b78228'}}>/ table</span></div>
  <div style={{fontSize:39,color:muted,marginTop:11}}>Roads &amp; Cities · A prototype game</div>
  <div style={{background:amber,borderRadius:50,padding:'18px 42px',fontSize:28,fontWeight:850,marginTop:45}}>Join the early access list →</div>
  <div style={{fontSize:27,fontWeight:850,color:'#94651d',marginTop:24}}>passi.cloud/board-games/</div>
  <div style={{position:'absolute',bottom:49,fontSize:23,color:muted}}>Platform in development · Early access</div>
</AbsoluteFill>;

export const TileVideo = () => <AbsoluteFill style={{background:cream,color:ink,fontFamily:'Segoe UI, Arial, sans-serif',overflow:'hidden'}}>
  <div style={{position:'absolute',inset:0,backgroundImage:'radial-gradient(circle at 83% 45%,#e9e0c9 0,#f7f2e8 53%)'}}/>
  <Sequence from={0} durationInFrames={150}><Fade duration={150}><Hero/></Fade></Sequence>
  <Sequence from={150} durationInFrames={150}><Fade duration={150}><Join/></Fade></Sequence>
  <Sequence from={300} durationInFrames={150}><Fade duration={150}><Suggest/></Fade></Sequence>
  <Sequence from={450} durationInFrames={150}><Fade duration={150}><Place/></Fade></Sequence>
  <Sequence from={600} durationInFrames={150}><Fade duration={150}><Scores/></Fade></Sequence>
  <Sequence from={750} durationInFrames={150}><Fade duration={150}><Outro/></Fade></Sequence>
</AbsoluteFill>;

export const TileComposition = () => <Composition id="PassiTableTilesEn" component={TileVideo} durationInFrames={900} fps={30} width={1920} height={1080}/>;
