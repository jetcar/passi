import React from 'react';
import {AbsoluteFill, Composition, interpolate, Sequence, spring, staticFile, useCurrentFrame, useVideoConfig} from 'remotion';
import {art, board, suggestion, type BoardTile} from './tile-fixture';

const P={ink:'#172126',cream:'#f7f2e8',amber:'#f3b84b',gold:'#a87825',sage:'#9ab79b',purple:'#b6a8c9',muted:'#63706b',line:'#d9d1c3',tv:'#172c2b'};
const clamp={extrapolateLeft:'clamp' as const,extrapolateRight:'clamp' as const};
const inOut=(frame:number,duration:number)=>interpolate(frame,[0,15,duration-15,duration],[0,1,1,0],clamp);

const Tile:React.FC<{tile:BoardTile;size:number;ghost?:boolean}>=({tile,size,ghost=false})=>{
  const a=art[tile.kind];
  return <div style={{width:size,height:size,position:'relative',overflow:'hidden',border:ghost?`3px dashed ${P.amber}`:'1px solid #617c49',boxSizing:'border-box',borderRadius:ghost?7:2,background:'#819e54',boxShadow:ghost?`0 0 28px ${P.amber}99`:undefined}}>
    <div style={{position:'absolute',inset:0,backgroundImage:`url(${staticFile('reviewed-tile-atlas.png')})`,backgroundSize:'400% 400%',backgroundPosition:`${a.x*100/3}% ${a.y*100/3}%`,transform:`rotate(${tile.rot*90+(a.extraRotation??0)}deg)`,opacity:ghost?.65:1}}/>
  </div>;
};

const TileBoard:React.FC<{size?:number;ghost?:boolean;showMeeples?:boolean}>=({size=92,ghost=false,showMeeples=true})=><div style={{width:size*4,height:size*4,position:'relative',border:'6px solid #667d55',background:'#5b7148',boxShadow:'0 12px 28px #101c1744'}}>
  {Array.from({length:16},(_,i)=><div key={i} style={{position:'absolute',left:i%4*size,top:Math.floor(i/4)*size,width:size,height:size,boxSizing:'border-box',border:'1px solid #d2debf3c'}}/>)}
  {board.map(t=><div key={`${t.x},${t.y}`} style={{position:'absolute',left:(t.x+1)*size,top:(t.y+2)*size}}><Tile tile={t} size={size}/></div>)}
  {ghost&&<div style={{position:'absolute',left:(suggestion.x+1)*size,top:(suggestion.y+2)*size}}><Tile tile={suggestion} size={size} ghost/></div>}
  {showMeeples&&<><div style={{position:'absolute',left:size*1.43,top:size*2.39,fontSize:size*.27,textShadow:'1px 2px 3px #07140e'}}>🔵</div><div style={{position:'absolute',left:size*1.43,top:size*3.36,fontSize:size*.27,textShadow:'1px 2px 3px #07140e'}}>🔴</div></>}
</div>;

const TileMosaic=()=>{
  const kinds=[board[1],board[2],board[0],board[3]];
  return <div style={{display:'grid',gridTemplateColumns:'repeat(2,92px)',width:184,boxShadow:'0 7px 15px #1f382744'}}>{kinds.map((t,i)=><Tile key={i} tile={t} size={92}/>)}</div>;
};

const AbstractArt:React.FC<{type:'space'|'words'|'dice';width?:number;height?:number}>=({type,width=184,height=184})=>{
  if(type==='space')return <div style={{width,height,position:'relative',background:'radial-gradient(circle at 60% 40%,#6f6398,#292b4a 65%)',overflow:'hidden'}}><svg viewBox="0 0 184 184" width="100%" height="100%"><path d="M22 129L70 78L120 112L158 37M70 78L42 31M120 112L157 151" stroke="#cbd6ff" strokeWidth="4" opacity=".7" fill="none"/>{[[22,129],[70,78],[120,112],[158,37],[42,31],[157,151]].map(([x,y],i)=><circle key={i} cx={x} cy={y} r={i===2?12:7} fill={i===2?P.amber:'#fff8cf'}/>)}</svg></div>;
  if(type==='words')return <div style={{width,height,background:'#a7bd9f',display:'flex',alignItems:'center',justifyContent:'center'}}><div style={{display:'grid',gridTemplateColumns:'repeat(3,45px)',gap:5,transform:'rotate(-7deg)'}}>{['P','L','A','Y','?','!'].map((c,i)=><div key={i} style={{height:45,background:'#f7edd4',border:'2px solid #667d68',borderRadius:5,display:'flex',justifyContent:'center',alignItems:'center',fontSize:28,fontWeight:900,color:P.ink}}>{c}</div>)}</div></div>;
  return <div style={{width,height,background:'#cfb0a5',display:'flex',alignItems:'center',justifyContent:'center',gap:10}}>{[1,5].map(n=><div key={n} style={{width:66,height:66,background:'#fff3e3',borderRadius:13,boxShadow:'0 6px 8px #6e453b55',display:'grid',placeItems:'center',color:'#9d6655',fontSize:38,fontWeight:900,transform:`rotate(${n===1?-15:12}deg)`}}>{n===1?'•':'⁙'}</div>)}</div>;
};

type GameCard={title:string;kind:string;status:string;art:'tiles'|'space'|'words'|'dice'};
const games:GameCard[]=[
  {title:'Roads & Cities',kind:'Tile strategy',status:'Prototype',art:'tiles'},
  {title:'Star routes',kind:'Space strategy',status:'Concept',art:'space'},
  {title:'Word paths',kind:'Word game',status:'Concept',art:'words'},
  {title:'Dice tactics',kind:'Quick play',status:'Concept',art:'dice'},
];
const GameCardView:React.FC<{game:GameCard;compact?:boolean}>=({game,compact=false})=><div style={{width:compact?345:410,height:compact?180:215,background:'#fffaf1',border:`2px solid ${P.line}`,borderRadius:19,overflow:'hidden',display:'flex',boxShadow:'0 14px 30px #17212618'}}>
  <div style={{width:compact?150:184,overflow:'hidden',flexShrink:0}}>{game.art==='tiles'?<TileMosaic/>:<AbstractArt type={game.art} width={compact?150:184} height={compact?180:215}/>}</div>
  <div style={{padding:compact?'23px 14px':'28px 18px',minWidth:0}}><div style={{fontSize:compact?19:22,fontWeight:900,lineHeight:1.1}}>{game.title}</div><div style={{fontSize:compact?14:17,color:P.muted,marginTop:12}}>{game.kind}</div><div style={{fontSize:12,fontWeight:900,letterSpacing:1,color:P.gold,marginTop:27,textTransform:'uppercase'}}>{game.status}</div></div>
</div>;

const Phone:React.FC<{mode:'turn'|'hint'|'library';scale?:number;tilt?:number}>=({mode,scale=1,tilt=0})=><div style={{width:248,height:470,background:P.ink,border:'8px solid #405054',borderRadius:39,boxShadow:'0 21px 42px #17212655',transform:`rotate(${tilt}deg) scale(${scale})`,overflow:'hidden',boxSizing:'border-box',position:'relative'}}>
  <div style={{position:'absolute',top:8,left:78,width:70,height:12,borderRadius:10,background:'#071216'}}/>
  <div style={{padding:'37px 16px',color:'#fffaf0'}}><div style={{color:P.amber,fontSize:13,fontWeight:900,letterSpacing:1}}>PASSI TABLE</div>
    {mode==='turn'&&<><div style={{fontSize:16,color:'#b4c5ba',marginTop:25}}>YOUR TURN</div><div style={{fontSize:26,fontWeight:900,marginTop:8}}>Choose your tile</div><div style={{display:'flex',justifyContent:'center',marginTop:24}}><Tile tile={suggestion} size={135}/></div><div style={{fontSize:15,marginTop:21}}>Straight road · 0°</div><div style={{background:P.amber,color:P.ink,borderRadius:8,textAlign:'center',padding:11,fontSize:15,fontWeight:900,marginTop:16}}>Place suggested tile</div></>}
    {mode==='hint'&&<><div style={{fontSize:16,color:'#b4c5ba',marginTop:25}}>HELPFUL HINT</div><div style={{fontSize:29,fontWeight:900,marginTop:12,lineHeight:1.13}}>Road meets road.</div><div style={{background:'#314b3c',borderLeft:`5px solid ${P.amber}`,borderRadius:8,padding:13,fontSize:16,lineHeight:1.35,marginTop:25}}>The straight road fits the highlighted space at 0°.</div><div style={{color:'#c8d4c7',fontSize:14,marginTop:25}}>Why? Its south road joins the existing road.</div></>}
    {mode==='library'&&<><div style={{fontSize:16,color:'#b4c5ba',marginTop:25}}>YOUR LIBRARY</div><div style={{fontSize:27,fontWeight:900,marginTop:10}}>Pick a game</div>{games.slice(0,3).map((g,i)=><div key={g.title} style={{display:'flex',alignItems:'center',borderBottom:'1px solid #4e6659',padding:'15px 0',fontSize:15,gap:10}}><span style={{width:17,height:17,borderRadius:4,background:[P.amber,P.purple,P.sage][i]}}/>{g.title}</div>)}</>}
  </div><div style={{position:'absolute',bottom:13,left:17,fontSize:9,color:'#b5c4b9'}}>ANIMATED CONCEPT</div>
</div>;

const TV:React.FC<{mode:'library'|'setup'|'hint';scale?:number}>=({mode,scale=1})=><div style={{width:900,height:590,background:P.ink,border:'7px solid #2c3e40',borderRadius:29,boxShadow:'0 29px 65px #17212648',padding:15,boxSizing:'border-box',transform:`scale(${scale})`,position:'relative'}}>
  <div style={{height:'100%',background:P.tv,borderRadius:14,padding:'26px 28px',boxSizing:'border-box',color:'#f7f0e6',overflow:'hidden'}}>
    <div style={{display:'flex',justifyContent:'space-between',fontSize:24,fontWeight:900}}><span>{mode==='library'?'CHOOSE A GAME':'ROADS & CITIES'}</span><span style={{fontSize:16,fontWeight:600,color:'#c5d4c8'}}>{mode==='library'?'Illustrative game library':'Maya · Noah · Ella'}</span></div>
    {mode==='library'?<div style={{display:'grid',gridTemplateColumns:'repeat(2,1fr)',gap:15,marginTop:25}}>{games.map(g=><div key={g.title} style={{background:'#30443a',borderRadius:11,padding:'16px 16px',display:'flex',alignItems:'center',gap:14,height:196,boxSizing:'border-box'}}><div style={{width:124,height:124,overflow:'hidden',flexShrink:0,transform:'scale(.68)',transformOrigin:'top left'}}>{g.art==='tiles'?<TileMosaic/>:<AbstractArt type={g.art}/>}</div><div style={{marginLeft:-38}}><div style={{fontSize:20,fontWeight:800}}>{g.title}</div><div style={{fontSize:13,color:'#afc3b2',marginTop:8}}>{g.kind}</div><div style={{fontSize:11,color:P.amber,marginTop:14,textTransform:'uppercase'}}>{g.status}</div></div></div>)}</div>
      :<div style={{display:'flex',gap:29,marginTop:22,alignItems:'center'}}><TileBoard size={103} ghost={mode==='hint'}/><div style={{width:284}}>
        <div style={{color:'#afc4b4',fontSize:16,letterSpacing:2,fontWeight:800}}>{mode==='setup'?'TABLE READY':'LIVE GAME'}</div>
        {mode==='setup'?<div style={{marginTop:25}}>{[['✓','Players joined'],['✓','Board prepared'],['✓','Rules at hand'],['✓','Scoring on']].map(([check,label])=><div key={label} style={{display:'flex',gap:14,alignItems:'center',padding:'12px 0',borderBottom:'1px solid #50685b',fontSize:20}}><b style={{color:P.amber}}>{check}</b>{label}</div>)}</div>:<><div style={{fontSize:20,fontWeight:900,marginTop:29}}>Suggested spot</div><div style={{fontSize:16,color:'#c4d5c8',lineHeight:1.35,marginTop:11}}>A straight road can join here at 0°.</div><div style={{marginTop:33,fontSize:16,color:'#a9c0ad'}}>Scores</div><div style={{fontSize:25,fontWeight:800,marginTop:9}}>Maya 14 · Noah 12</div></>}
      </div></div>}
  </div><div style={{position:'absolute',bottom:-30,left:'50%',width:200,height:27,background:'#2c3e40',transform:'translateX(-50%)',clipPath:'polygon(31% 0,69% 0,76% 100%,24% 100%)'}}/>
</div>;

const Frame:React.FC<{step:string;eyebrow:string;title:React.ReactNode;body:string;caption:string;planned?:boolean;children:React.ReactNode}>=({step,eyebrow,title,body,caption,planned=false,children})=>{
  const f=useCurrentFrame();const {fps}=useVideoConfig();const enter=spring({frame:f,fps,config:{damping:20,stiffness:85}});
  return <AbsoluteFill style={{padding:'113px 100px 104px',boxSizing:'border-box'}}>
    <div style={{position:'absolute',top:47,left:100,fontSize:28,fontWeight:950,letterSpacing:-1}}>passi <span style={{color:P.gold}}>/ table</span></div>
    <div style={{position:'absolute',top:53,right:100,color:planned?'#8a5d1b':P.muted,fontSize:18,fontWeight:900,letterSpacing:1.3,background:planned?'#f9dfab':undefined,padding:planned?'8px 16px':undefined,borderRadius:planned?20:undefined}}>{planned?'PLANNED FEATURE · CONCEPT':'PLATFORM VISION · ANIMATED CONCEPT'}</div>
    <div style={{height:'100%',display:'flex',alignItems:'center',justifyContent:'space-between',gap:36}}><div style={{width:680,flexShrink:0,opacity:enter,transform:`translateY(${(1-enter)*39}px)`}}><div style={{color:P.gold,fontSize:22,fontWeight:900,letterSpacing:3.2}}>{eyebrow}</div><div style={{fontSize:73,fontWeight:950,lineHeight:1.06,letterSpacing:-3.1,marginTop:23}}>{title}</div><div style={{fontSize:29,color:P.muted,lineHeight:1.37,marginTop:25}}>{body}</div>{planned&&<div style={{marginTop:28,color:'#8a5d1b',fontSize:20,fontWeight:850}}>Planned workflow · review and refine</div>}</div><div style={{flex:'0 0 auto'}}>{children}</div></div>
    <div style={{position:'absolute',bottom:37,left:100,right:100,borderTop:`2px solid ${P.line}`,paddingTop:15,display:'flex',justifyContent:'space-between',fontSize:23,fontWeight:700}}><span>{caption}</span><span style={{color:P.gold,fontSize:19,fontWeight:900,letterSpacing:1}}>{step} / 08</span></div>
  </AbsoluteFill>;
};

const Hero=()=>{
  const f=useCurrentFrame();
  return <Frame step="01" eyebrow="YOUR TABLE, MORE GAMES" title={<>Many games.<br/><span style={{color:P.gold}}>One easy table.</span></>} body="Passi Table brings a growing game library to your TV and phones." caption="Choose a game, gather your players, and begin together.">
    <div style={{width:880,display:'grid',gridTemplateColumns:'repeat(2,1fr)',gap:16,transform:`rotate(${Math.sin(f/40)*.5}deg)`}}>{games.map(g=><GameCardView key={g.title} game={g}/>)}</div>
  </Frame>;
};

const Library=()=> <Frame step="02" eyebrow="A LIBRARY FOR GAME NIGHT" title={<>Find your<br/><span style={{color:P.gold}}>next game.</span></>} body="Explore catalog picks, original ideas, and tabletop adaptations." caption="Roads & Cities is one prototype example among many possible games.">
  <div style={{width:900,height:620,position:'relative'}}><div style={{position:'absolute',top:12,left:0}}><TV mode="library" scale={.94}/></div><div style={{position:'absolute',right:2,bottom:-13}}><Phone mode="library" scale={.67} tilt={8}/></div></div>
</Frame>;

const Setup=()=> <Frame step="03" eyebrow="FIRST PLAY, MADE EASIER" title={<>Setup and rules,<br/><span style={{color:P.gold}}>ready to go.</span></>} body="The shared screen can guide setup, explain the rules, and keep score." caption="The table stays focused on playing together.">
  <div style={{width:900,height:620,position:'relative'}}><div style={{position:'absolute',top:12,left:0}}><TV mode="setup" scale={.94}/></div><div style={{position:'absolute',right:2,bottom:-13}}><Phone mode="turn" scale={.67} tilt={8}/></div></div>
</Frame>;

const Hints=()=> <Frame step="04" eyebrow="HELP AT THE RIGHT MOMENT" title={<>A hint when<br/><span style={{color:P.gold}}>you need one.</span></>} body="Contextual prompts help players understand a move without stopping the game." caption="A legal tile placement is highlighted on the shared board.">
  <div style={{width:900,height:620,position:'relative'}}><div style={{position:'absolute',top:12,left:0}}><TV mode="hint" scale={.94}/></div><div style={{position:'absolute',right:2,bottom:-13}}><Phone mode="hint" scale={.67} tilt={8}/></div></div>
</Frame>;

const UploadArt=()=> <div style={{width:790,height:550,background:'#fffaf1',border:`3px solid ${P.line}`,borderRadius:25,boxShadow:'0 25px 55px #17212622',padding:29,boxSizing:'border-box'}}>
  <div style={{fontSize:22,fontWeight:900}}>Create from your tabletop materials</div><div style={{fontSize:16,color:P.muted,marginTop:8}}>PLANNED WORKFLOW · CONCEPT</div>
  <div style={{display:'flex',gap:16,marginTop:27}}>
    <div style={{width:210,height:210,background:'#c3d3a8',borderRadius:13,overflow:'hidden',display:'grid',placeItems:'center'}}><div style={{transform:'rotate(-8deg) scale(.78)'}}><TileMosaic/></div></div>
    <div style={{width:210,height:210,background:'#b9a8cb',borderRadius:13,display:'flex',alignItems:'center',justifyContent:'center',gap:5}}>{['A','B','C'].map((c,i)=><div key={c} style={{width:52,height:80,background:'#fff8ed',borderRadius:8,transform:`rotate(${(i-1)*13}deg)`,display:'grid',placeItems:'center',fontSize:25,fontWeight:900}}>{c}</div>)}</div>
    <div style={{width:210,height:210,background:'#e3bfa9',borderRadius:13,display:'flex',justifyContent:'center',alignItems:'center',fontSize:60}}>🎲 ♟</div>
  </div>
  <div style={{display:'flex',gap:16,marginTop:17,fontSize:16,fontWeight:800,color:P.muted}}><div style={{width:210}}>BOARD PHOTO</div><div style={{width:210}}>CARD PHOTOS</div><div>PIECES PHOTO</div></div>
  <div style={{marginTop:23,border:`2px dashed ${P.sage}`,borderRadius:13,padding:'20px 23px',fontSize:21,fontWeight:800,color:'#546a57'}}>＋ Rulebook or rules notes <span style={{fontSize:15,color:P.muted,fontWeight:600,marginLeft:15}}>PDF · images · text</span></div>
</div>;

const Upload=()=> <Frame step="05" planned eyebrow="PLANNED GAME CREATION" title={<>Your tabletop game,<br/><span style={{color:P.gold}}>as a draft.</span></>} body="A future workflow would start with photos of the board, cards, pieces, and rules." caption="Turn photos and rules into a playable draft."><UploadArt/></Frame>;

const AgentArt=()=> <div style={{width:790,height:550,background:'#fffaf1',border:`3px solid ${P.line}`,borderRadius:25,boxShadow:'0 25px 55px #17212622',padding:30,boxSizing:'border-box'}}>
  <div style={{display:'flex',alignItems:'center',gap:16}}><div style={{width:58,height:58,borderRadius:18,background:P.purple,display:'grid',placeItems:'center',fontSize:33}}>✦</div><div><div style={{fontSize:23,fontWeight:900}}>Draft assistant</div><div style={{fontSize:15,color:P.muted}}>PLANNED · CONCEPT</div></div></div>
  <div style={{display:'grid',gridTemplateColumns:'1fr 1fr',gap:18,marginTop:26}}><div style={{background:'#e8ede1',borderRadius:13,padding:20,height:160,boxSizing:'border-box'}}><div style={{fontSize:17,fontWeight:900}}>Organizing materials</div><div style={{fontSize:15,color:P.muted,lineHeight:1.7,marginTop:12}}>✓ Identify components<br/>✓ Outline turn order<br/>◌ Draft scoring rules</div></div><div style={{background:'#efe9f3',borderRadius:13,padding:20,height:160,boxSizing:'border-box'}}><div style={{fontSize:17,fontWeight:900}}>Needs clarification</div><div style={{fontSize:18,lineHeight:1.35,marginTop:15}}>“What ends a round in your game?”</div></div></div>
  <div style={{background:'#f9dfab',borderRadius:13,padding:20,marginTop:19,fontSize:18,lineHeight:1.35}}><b>Your answer guides the draft.</b> Clarify how a round ends.</div>
</div>;

const Agent=()=> <Frame step="06" planned eyebrow="AI-ASSISTED DRAFTING" title={<>An agent prepares.<br/><span style={{color:P.gold}}>You clarify.</span></>} body="The planned assistant would organize the materials and ask questions when rules are unclear." caption="Answer a few questions. Shape your game."><AgentArt/></Frame>;

const ReviewArt=()=> <div style={{width:790,height:550,display:'flex',gap:17,alignItems:'center'}}><div style={{width:480,height:525,background:'#fffaf1',border:`3px solid ${P.line}`,borderRadius:24,boxShadow:'0 20px 40px #17212622',padding:25,boxSizing:'border-box'}}><div style={{fontSize:24,fontWeight:900}}>Review game draft</div><div style={{fontSize:15,color:P.gold,fontWeight:900,marginTop:7}}>PLANNED · CONCEPT</div>{[['Components','Review names and counts'],['Turn order','Confirm each phase'],['Scoring','Check every condition']].map(([head,detail])=><div key={head} style={{borderBottom:`1px solid ${P.line}`,padding:'20px 0',display:'flex',gap:12}}><div style={{width:26,height:26,border:`2px solid ${P.sage}`,borderRadius:6,flexShrink:0}}/><div><div style={{fontSize:18,fontWeight:900}}>{head}</div><div style={{color:P.muted,fontSize:15,marginTop:4}}>{detail}</div></div></div>)}<div style={{background:P.amber,borderRadius:12,padding:14,textAlign:'center',fontSize:18,fontWeight:900,marginTop:21}}>Save reviewed draft</div></div><div style={{fontSize:38,color:P.gold}}>→</div><div style={{width:235,height:277,background:'#fffaf1',border:`3px solid ${P.line}`,borderRadius:20,overflow:'hidden',boxShadow:'0 20px 40px #17212622'}}><div style={{height:150,display:'grid',placeItems:'center',background:'#e3bfa9',fontSize:61}}>🎲</div><div style={{fontSize:20,fontWeight:900,margin:'17px 15px 0'}}>Your game</div><div style={{fontSize:13,fontWeight:900,color:P.gold,margin:'9px 15px'}}>DRAFT · PLANNED</div></div></div>;

const Review=()=> <Frame step="07" planned eyebrow="YOUR RULES, YOUR DECISION" title={<>Review. Refine.<br/><span style={{color:P.gold}}>Save to library.</span></>} body="You would check and edit the draft before adding it to your personal game library." caption="A human approves the result before a game is saved."><ReviewArt/></Frame>;

const Outro=()=> <AbsoluteFill style={{display:'flex',alignItems:'center',justifyContent:'center',flexDirection:'column',textAlign:'center'}}>
  <div style={{position:'absolute',top:54,right:100,color:P.muted,fontSize:18,fontWeight:900,letterSpacing:1.2}}>PLATFORM VISION · ANIMATED CONCEPT</div>
  <div style={{display:'flex',gap:13,transform:'scale(.78)',transformOrigin:'center',height:200}}>{games.map(g=><div key={g.title} style={{width:180,height:180,overflow:'hidden',borderRadius:14,boxShadow:'0 9px 20px #17212644'}}>{g.art==='tiles'?<TileMosaic/>:<AbstractArt type={g.art}/>}</div>)}</div>
  <div style={{fontSize:101,fontWeight:950,letterSpacing:-5,marginTop:17}}>passi <span style={{color:P.gold}}>/ table</span></div>
  <div style={{fontSize:39,color:P.muted,marginTop:9}}>Many games. One easy table.</div>
  <div style={{background:P.amber,borderRadius:45,padding:'18px 43px',fontSize:28,fontWeight:900,marginTop:42}}>Join the early access list →</div>
  <div style={{fontSize:27,color:P.gold,fontWeight:900,marginTop:22}}>passi.cloud/board-games/</div>
  <div style={{position:'absolute',bottom:57,color:P.muted,fontSize:22}}>Platform in development · AI game creation is planned</div>
</AbsoluteFill>;

export const PlatformVideo=()=> <AbsoluteFill style={{background:P.cream,color:P.ink,fontFamily:'Segoe UI, Arial, sans-serif',overflow:'hidden'}}><div style={{position:'absolute',inset:0,backgroundImage:'radial-gradient(circle at 80% 45%,#ece2cc 0,#f7f2e8 54%)'}}/>
  <Sequence from={0} durationInFrames={150}><FadeScene duration={150}><Hero/></FadeScene></Sequence>
  <Sequence from={150} durationInFrames={150}><FadeScene duration={150}><Library/></FadeScene></Sequence>
  <Sequence from={300} durationInFrames={150}><FadeScene duration={150}><Setup/></FadeScene></Sequence>
  <Sequence from={450} durationInFrames={150}><FadeScene duration={150}><Hints/></FadeScene></Sequence>
  <Sequence from={600} durationInFrames={150}><FadeScene duration={150}><Upload/></FadeScene></Sequence>
  <Sequence from={750} durationInFrames={150}><FadeScene duration={150}><Agent/></FadeScene></Sequence>
  <Sequence from={900} durationInFrames={150}><FadeScene duration={150}><Review/></FadeScene></Sequence>
  <Sequence from={1050} durationInFrames={150}><FadeScene duration={150}><Outro/></FadeScene></Sequence>
</AbsoluteFill>;

const FadeScene:React.FC<{duration:number;children:React.ReactNode}>=({duration,children})=>{const f=useCurrentFrame();return <AbsoluteFill style={{opacity:inOut(f,duration)}}>{children}</AbsoluteFill>};
export const PlatformComposition=()=> <Composition id="PassiTablePlatformEn" component={PlatformVideo} durationInFrames={1200} fps={30} width={1920} height={1080}/>;
