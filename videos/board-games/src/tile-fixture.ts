// The artwork coordinates and edge data mirror src/games/carcassonne/index.ts and edges.ts.
// This fixture is shared with the board-games landing page. Rotations are clockwise quarter-turns.
export type TileKind = 'start' | 'city' | 'cityCorner' | 'field' | 'straight' | 'bend' | 'abbeyPlain';
export type BoardTile = {x: number; y: number; kind: TileKind; rot: 0 | 1 | 2 | 3};

export const art: Record<TileKind, {x: number; y: number; extraRotation?: number}> = {
  start: {x: 0, y: 0}, city: {x: 1, y: 0}, cityCorner: {x: 2, y: 0},
  field: {x: 2, y: 1}, straight: {x: 3, y: 1}, bend: {x: 1, y: 2},
  abbeyPlain: {x: 1, y: 3},
};

const edges: Record<TileKind, readonly ['city' | 'road' | 'field', 'city' | 'road' | 'field', 'city' | 'road' | 'field', 'city' | 'road' | 'field']> = {
  start: ['city','road','field','road'], city: ['city','field','field','field'],
  cityCorner: ['city','city','field','field'], field: ['field','field','field','field'],
  straight: ['road','field','road','field'], bend: ['road','road','field','field'],
  abbeyPlain: ['field','field','field','field'],
};

export const board: BoardTile[] = [
  {x:0,y:0,kind:'start',rot:0},
  {x:0,y:-1,kind:'cityCorner',rot:1},
  {x:1,y:-1,kind:'city',rot:3},
  {x:1,y:0,kind:'straight',rot:1},
  {x:2,y:0,kind:'bend',rot:3},
  {x:2,y:-1,kind:'straight',rot:0},
  {x:-1,y:0,kind:'bend',rot:1},
  {x:-1,y:1,kind:'straight',rot:0},
  {x:0,y:1,kind:'abbeyPlain',rot:0},
  {x:1,y:1,kind:'field',rot:0},
  {x:-1,y:-1,kind:'field',rot:0},
  {x:0,y:-2,kind:'abbeyPlain',rot:0},
  {x:1,y:-2,kind:'field',rot:0},
  {x:2,y:1,kind:'field',rot:0},
];

export const suggestion: BoardTile = {x:2,y:-2,kind:'straight',rot:0};

const edgeAt = (t: BoardTile, worldSide: number) => edges[t.kind][(worldSide - t.rot + 4) % 4];
const directions = [[0,-1],[1,0],[0,1],[-1,0]] as const;

// Validate all visible adjacencies and the suggested placement at module load.
const validate = (tiles: BoardTile[]) => {
  const placed = new Map<string, BoardTile>();
  for (const tile of tiles) {
    const key = `${tile.x},${tile.y}`;
    if (placed.has(key)) throw new Error(`Duplicate tile ${key}`);
    let touches = placed.size === 0;
    for (let side = 0; side < 4; side++) {
      const [dx,dy] = directions[side];
      const neighbor = placed.get(`${tile.x + dx},${tile.y + dy}`);
      if (!neighbor) continue;
      touches = true;
      if (edgeAt(tile,side) !== edgeAt(neighbor,(side+2)%4)) {
        throw new Error(`Edge mismatch at ${key} side ${side}`);
      }
    }
    if (!touches) throw new Error(`Disconnected tile ${key}`);
    placed.set(key,tile);
  }
};
validate(board);
validate([...board,suggestion]);
