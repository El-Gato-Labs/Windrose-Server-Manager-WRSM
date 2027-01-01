import { getMap, type MapLandmass, type MapPoint, type MapState, type Player } from '../api';
import {
  formatCoordinates,
  parseMapOrientation,
  worldBoundsToScreen,
  worldToScreen,
  type MapOrientation
} from '../coordinates';
import { append, el, emptyState, errorState, type ViewContext, workspace } from '../dom';
import { resolveResource } from '../mapResourceCatalog';
import { createSlotList, type Slot } from '../patch';

const MAP_REFRESH_MS = 5000;
const LOCAL_ICON_ROOT = '/wrsm/icons/windrose';
const ACTOR_PARTIAL_BASELINE = 50;
const ACTOR_PARTIAL_RATIO = 0.5;
const ACTOR_RETENTION_MS = 60000;
const MAX_INTERACTION_ZOOM = 14;

function coordinates(player: Player): string {
  return formatCoordinates(player);
}

type LayerPoint = {
  name: string;
  kind: LayerKind;
  key: string;
  iconUrl: string | null;
  alive?: boolean;
  x: number;
  y: number;
  z: number;
};

type StoredLayerPoint = LayerPoint & {
  storeKey: string;
  lastSeenAt: number;
  missingSinceAt: number | null;
};

type LayerKind = 'player' | 'mob' | 'ship' | 'fast-travel' | 'building' | 'resource' | 'location' | 'pickup' | 'poi';

type MapBounds = {
  minX: number;
  maxX: number;
  minY: number;
  maxY: number;
};

type RenderedLandmass = MapLandmass & {
  seed: number;
  parts: number;
};

type MapFilterState = {
  layers: Record<LayerKind, boolean>;
  entities: Record<string, boolean>;
  expanded: Record<LayerKind, boolean>;
  search: string;
  panelOpen: boolean;
};

type MapViewState = {
  zoom: number;
  panX: number;
  panY: number;
};

type EntityFilter = {
  key: string;
  label: string;
  kind: LayerKind;
  count: number;
  iconUrl: string | null;
};

const LAYER_ORDER: LayerKind[] = ['player', 'ship', 'mob', 'fast-travel', 'resource', 'location'];
const FOCUSED_LAYER_KINDS = new Set<LayerKind>(LAYER_ORDER);

function isFocusedLayerKind(kind: LayerKind): boolean {
  return FOCUSED_LAYER_KINDS.has(kind);
}

const ITEM_ICON_PATHS: Record<string, string> = {
  'aloe leaf': 'items/new/t_itemicon_resources_t02_aloeleaf_01.webp',
  aloe: 'items/new/t_itemicon_resources_t02_aloeleaf_01.webp',
  banana: 'items/new/t_itemicon_resources_t01_banana_01.webp',
  bromeliad: 'items/new/t_itemicon_raw_alchemy_bromeliaceae_t2.webp',
  'cane sugar': 'items/new/t_itemicon_loot_tortuga_canesugar_01.webp',
  clay: 'items/new/t_itemicon_raw_resource_clay_t1.webp',
  coconut: 'items/new/t_itemicon_craft_salve_rangedmg_t3.webp',
  wood: 'items/new/t_itemicon_raw_resource_wood_t1.webp'
};

const ITEM_ICON_ALIASES: Array<[string, string]> = [
  ['aloe', 'aloe leaf'],
  ['bromeliad', 'bromeliad'],
  ['cane sugar', 'cane sugar'],
  ['clay', 'clay'],
  ['coconut', 'coconut'],
  ['banana', 'banana'],
  ['wood', 'wood']
];

type ActorIconEntry = {
  terms: string[];
  icon: string;
};

const FAST_TRAVEL_ICON_PATH = 'map/t_iconpoi_fasttravel.png';
const TOWN_ICON_PATH = 'map/t_mapicon_settlement.png';
const UNKNOWN_LOCATION_ICON_PATH = 'map/t_iconpoi_unrecognized.png';

// The first entry with a matching term wins, so the specific ones come first.
const SHIP_ICON_ENTRIES: ActorIconEntry[] = [
  { terms: ['shallowboat', 'rowboat', 'longboat', 'boat', 'raft'], icon: 'map/t_mapicon_boat.png' },
  { terms: ['brigantine', 'galleon', 'galeon', 'merchant', 'royal', 'sloop', 'schooner'], icon: 'map/t_mapicon_ship.png' },
  { terms: ['blackbeardfrigate', 'frigateblackbeard'], icon: 'ships/ship-frigate-blackbeard.webp' },
  { terms: ['brethrenfrigate', 'frigatebrethren'], icon: 'ships/ship-frigate-brethren.webp' },
  { terms: ['blackbeardketch', 'ketchblackbeard'], icon: 'ships/ship-ketch-blackbeard.webp' },
  { terms: ['brethrenketch', 'ketchbrethren'], icon: 'ships/ship-ketch-brethren.webp' },
  { terms: ['blackbeardbrig', 'brigblackbeard'], icon: 'ships/ship-brig-blackbeard.webp' },
  { terms: ['brethrenbrig', 'brigbrethren'], icon: 'ships/ship-brig-brethren.webp' },
  { terms: ['frigate'], icon: 'ships/ship-frigate.webp' },
  { terms: ['ketch'], icon: 'ships/ship-ketch.webp' },
  { terms: ['brig'], icon: 'ships/ship-brig.webp' }
];

const CREATURE_ICON_ENTRIES: ActorIconEntry[] = [
  { terms: ['blackbeard', 'regularsailor'], icon: 'map/t_mapicon_blackbeard.png' },
  { terms: ['drowned', 'thornfiddler', 'undead', 'skeleton'], icon: 'map/t_mapicon_undeads.png' },
  { terms: ['plague'], icon: 'map/t_iconpoi_corruption.png' },
  { terms: ['senkamati', 'corrupted', 'shamanhealer'], icon: 'map/t_mapicon_corrupted.png' },
  { terms: ['vendorbaker', 'baker'], icon: 'map/t_mapicon_vendor_baker.png' },
  { terms: ['vendorshipwright', 'shipwright'], icon: 'map/t_mapicon_vendor_shipwright.png' },
  { terms: ['vendorworkers', 'recruiter'], icon: 'map/t_mapicon_vendor_workers.png' },
  { terms: ['vendorstuff'], icon: 'map/t_mapicon_vendor_stuff.png' },
  { terms: ['vendor', 'trader'], icon: 'map/t_mapicon_vendor_general.png' },
  { terms: ['musketeer', 'grenadier', 'sergeant', 'npc', 'villager'], icon: 'map/t_mapicon_npc.png' },
  { terms: ['wolf', 'dodo', 'boar', 'sow', 'goat', 'crocodile', 'crab'], icon: 'map/t_iconpoi_animals.png' }
];

const LOCATION_ICON_ENTRIES: ActorIconEntry[] = [
  { terms: ['treasure map'], icon: 'items/new/t_itemicon_loot_misc_piratemap_t1.webp' },
  { terms: ['blackbeard crew'], icon: 'map/t_iconpoi_quest.png' },
  { terms: ['treasure grave', 'grave treasure'], icon: 'map/t_iconpoi_deathpoint.png' },
  { terms: ['dead mans chest', 'dead man chest'], icon: 'map/t_iconpoi_skull.png' },
  { terms: ['undead'], icon: 'map/t_mapicon_undeads.png' },
  { terms: ['merchant reef', 'wreck', 'reef'], icon: 'map/t_iconpoi_shipwreck.png' },
  { terms: ['crypt'], icon: 'map/t_mapicon_dungeon_03.png' },
  { terms: ['senkamati', 'corrupted'], icon: 'map/t_mapicon_corrupted.png' },
  { terms: ['blackbeard'], icon: 'map/t_mapicon_blackbeard.png' },
  { terms: ['smuggler camp', 'traveller treasure', 'traveler treasure'], icon: 'map/t_iconpoi_camp_smuggler.png' },
  { terms: ['panno'], icon: 'map/t_mapicon_pannoruins.png' },
  { terms: ['stargazer'], icon: 'map/t_mapicon_stargazertower.png' },
  { terms: ['defence', 'defense', 'fortress', 'fort'], icon: 'map/t_iconpoi_fort.png' },
  { terms: ['buccaneer hut'], icon: 'map/t_mapicon_hut_02.png' },
  { terms: ['storage'], icon: 'map/t_mapicon_outpost_01.png' },
  { terms: ['buccaneer'], icon: 'map/t_mapicon_buccaneers.png' },
  { terms: ['brethren'], icon: 'map/t_mapicon_brethren.png' },
  { terms: ['smuggler'], icon: 'map/t_mapicon_smugglers.png' },
  { terms: ['fisherman'], icon: 'map/t_mapicon_npc.png' },
  { terms: ['outpost'], icon: 'map/t_mapicon_outpost_02.png' },
  { terms: ['camp', 'enemy'], icon: 'map/t_iconpoi_coastalcamp.png' },
  { terms: ['trial', 'circle'], icon: 'map/t_mapicon_dungeon_03.png' },
  { terms: ['dungeon vase'], icon: 'map/t_iconpoi_mystery.png' },
  { terms: ['dungeon'], icon: 'map/t_mapicon_dungeon_04.png' },
  { terms: ['fire bowl', 'sanctuary'], icon: 'map/t_mapicon_firebowl.png' },
  { terms: ['boss arena', 'ancient temple'], icon: 'map/t_iconpoi_bossarena.png' },
  { terms: ['farm', 'field'], icon: 'map/t_iconpoi_farm.png' },
  { terms: ['cave'], icon: 'map/t_iconpoi_cave.png' },
  { terms: ['altar', 'sacrificial', 'sacrifice'], icon: 'map/t_mapicon_altar_02.png' },
  { terms: ['habitable'], icon: 'map/t_iconpoi_camp_player.png' },
  { terms: ['table'], icon: 'map/t_mapicon_table.png' },
  { terms: ['pool'], icon: 'map/t_mapicon_pool.png' },
  { terms: ['hut'], icon: 'map/t_iconpoi_hut.png' },
  { terms: ['quarry'], icon: 'map/t_iconpoi_mine.png' },
  { terms: ['mine'], icon: 'map/t_mapicon_mine.png' },
  { terms: ['treasure'], icon: 'map/t_iconpoi_treasure.png' },
  { terms: ['battle ruin'], icon: 'map/t_mapicon_ruins_02.png' },
  { terms: ['ruin'], icon: 'map/t_iconpoi_ruin.png' },
  { terms: ['village', 'civilian'], icon: 'map/t_mapicon_civilians.png' },
  { terms: ['town', 'settlement'], icon: 'map/t_mapicon_settlement.png' }
];

// For a resource the catalog does not know. These are whole words: "ore" is also part of "shore" and "store".
const RESOURCE_ICON_ENTRIES: ActorIconEntry[] = [
  { terms: ['ore', 'mineral', 'rock', 'stone', 'vein'], icon: 'map/t_iconpoi_ore.png' },
  { terms: ['plant', 'bush', 'shrub', 'herb', 'flower', 'tree'], icon: 'map/t_iconpoi_plants.png' },
  { terms: ['food', 'fruit', 'meat', 'fish'], icon: 'map/t_iconpoi_food.png' }
];

function pointCoordinates(point: LayerPoint): string {
  return formatCoordinates(point);
}

function iconUrl(path: string): string {
  return `${LOCAL_ICON_ROOT}/${path.toLowerCase()}`;
}

function normalizeEntityText(value: string): string {
  return value
    .replace(/([a-z])([A-Z])/g, '$1 $2')
    .replace(/[_-]+/g, ' ')
    .replace(/[^\w\s]/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
    .toLowerCase();
}

function compactEntityText(value: string): string {
  return normalizeEntityText(value).replace(/\s+/g, '');
}

function titleCaseEntity(value: string): string {
  return value
    .split(/\s+/)
    .filter(Boolean)
    .map((part) => part.length <= 2 ? part.toUpperCase() : `${part[0]?.toUpperCase() ?? ''}${part.slice(1)}`)
    .join(' ');
}

function humanizeActorName(kind: LayerKind, rawName: string): string {
  const resource = kind === 'resource' || kind === 'pickup' || kind === 'poi'
    ? resolveResource(rawName)
    : null;
  if (resource) {
    return resource.name;
  }

  if (!/[_.-]|[a-z][A-Z]|^(BP|CID|DID|EID|ID)[_-]/.test(rawName)) {
    return rawName.trim() || titleFromKind(kind);
  }

  const normalized = rawName
    .replace(/([a-z])([A-Z])/g, '$1 $2')
    .replace(/^BP[_-]/i, '')
    .replace(/[_-]C(?:[_-]\d+)?$/i, '')
    .replace(/[_-]\d+$/g, '')
    .replace(/^(cid|did|eid|id)[_-]/i, '')
    .replace(/^(resource|resources|node|pickup|mob|actor|mineral|foliage)[_-]/i, '')
    .replace(/[_-]t\d{1,2}$/i, '')
    .replace(/[_-]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim();

  return normalized.length > 0 ? titleCaseEntity(normalized) : titleFromKind(kind);
}

function titleFromKind(kind: LayerKind): string {
  return {
    player: 'Player',
    mob: 'Creature',
    ship: 'Ship',
    'fast-travel': 'Fast travel',
    building: 'Building',
    resource: 'Resource',
    location: 'Location',
    pickup: 'Pickup',
    poi: 'POI'
  }[kind];
}

function entityKey(kind: LayerKind, name: string): string {
  return `${kind}:${normalizeEntityText(name) || kind}`;
}

function resolveIconUrl(kind: LayerKind, name: string): string | null {
  const actorIconUrl = resolveActorIconUrl(kind, name);
  if (actorIconUrl) {
    return actorIconUrl;
  }

  const resource = kind === 'resource' || kind === 'pickup' || kind === 'poi'
    ? resolveResource(name)
    : null;
  if (resource) {
    return resource.iconUrl;
  }

  const normalized = normalizeEntityText(name);
  const exact = ITEM_ICON_PATHS[normalized];
  if (exact) {
    return iconUrl(exact);
  }

  for (const [needle, iconKey] of ITEM_ICON_ALIASES) {
    if (normalized.includes(needle)) {
      const path = ITEM_ICON_PATHS[iconKey];
      return path ? iconUrl(path) : null;
    }
  }

  if (kind === 'resource') {
    const words = normalized.split(' ');
    const generic = RESOURCE_ICON_ENTRIES.find((entry) => entry.terms.some((term) => words.includes(term)));
    return generic ? iconUrl(generic.icon) : null;
  }

  return null;
}

function resolveActorIconUrl(kind: LayerKind, name: string): string | null {
  if (kind === 'fast-travel') {
    return iconUrl(normalizeEntityText(name).startsWith('faction town') ? TOWN_ICON_PATH : FAST_TRAVEL_ICON_PATH);
  }

  const entries = kind === 'ship'
    ? SHIP_ICON_ENTRIES
    : kind === 'mob'
      ? CREATURE_ICON_ENTRIES
      : kind === 'location'
        ? LOCATION_ICON_ENTRIES
        : [];
  if (entries.length === 0) {
    return null;
  }

  const compact = compactEntityText(name);
  const normalized = normalizeEntityText(name);
  const match = entries.find((entry) => entry.terms.some((term) => {
    const compactTerm = compactEntityText(term);
    return compact === compactTerm ||
      compact.includes(compactTerm) ||
      normalized.includes(normalizeEntityText(term));
  }));

  if (match) {
    return iconUrl(match.icon);
  }

  return kind === 'location' ? iconUrl(UNKNOWN_LOCATION_ICON_PATH) : null;
}

function usesLargeWorldCoordinates(map: MapState): boolean {
  const world = readWorldBounds(map);
  return world !== null &&
    Math.max(world.maxX - world.minX, world.maxY - world.minY) > 1000;
}

function isUsablePoint(point: LayerPoint, map?: MapState): boolean {
  if (!Number.isFinite(point.x) || !Number.isFinite(point.y)) {
    return false;
  }

  if (!map || !usesLargeWorldCoordinates(map)) {
    return true;
  }

  return Number.isFinite(point.x) &&
    Number.isFinite(point.y) &&
    (Math.abs(point.x) >= 100 || Math.abs(point.y) >= 100);
}

/**
 * The orientation the tiles were generated in. Unsupported values are rejected before anything is drawn (see
 * renderMapData), so the legacy fallback here only keeps the bounds helpers total.
 */
function mapOrientation(map: MapState): MapOrientation {
  return parseMapOrientation(map.info.orientation) ?? 'legacy';
}

/**
 * All bounds and point projection below work in image space: X is the image's horizontal axis and Y its vertical axis.
 * For legacy tiles that equals the world axes; for north-up tiles it is world Y across and -world X down.
 */
function readWorldBounds(map: MapState): MapBounds | null {
  const { worldMinX, worldMaxX, worldMinY, worldMaxY } = map.info;
  return typeof worldMinX === 'number' &&
    typeof worldMaxX === 'number' &&
    typeof worldMinY === 'number' &&
    typeof worldMaxY === 'number' &&
    worldMaxX > worldMinX &&
    worldMaxY > worldMinY
    ? worldBoundsToScreen(mapOrientation(map), {
        minX: worldMinX,
        maxX: worldMaxX,
        minY: worldMinY,
        maxY: worldMaxY
      })
    : null;
}

function readIslandBounds(map: MapState): MapBounds | null {
  const bounds = map.info.islandBounds;
  return typeof bounds?.minX === 'number' &&
    typeof bounds.maxX === 'number' &&
    typeof bounds.minY === 'number' &&
    typeof bounds.maxY === 'number' &&
    bounds.maxX > bounds.minX &&
    bounds.maxY > bounds.minY
    ? worldBoundsToScreen(mapOrientation(map), {
        minX: bounds.minX,
        maxX: bounds.maxX,
        minY: bounds.minY,
        maxY: bounds.maxY
      })
    : null;
}

/**
 * Landmass fallback shapes arrive in world space. Converting them to image space moves the centre with the same
 * transform as every other point and swaps the box extents when the axes are exchanged; rotation is about the shape's
 * own centre and is unchanged by the quarter turn.
 */
function toScreenLandmass(orientation: MapOrientation, landmass: MapLandmass): MapLandmass {
  if (orientation !== 'north-up') {
    return landmass;
  }

  const center = worldToScreen(orientation, landmass.x, landmass.y);
  return {
    ...landmass,
    x: center.u,
    y: center.v,
    width: landmass.height,
    height: landmass.width
  };
}

function readScreenLandmasses(map: MapState): MapLandmass[] {
  const orientation = mapOrientation(map);
  return (Array.isArray(map.layout?.landmasses) ? map.layout.landmasses : [])
    .filter(isUsableLandmass)
    .map((landmass) => toScreenLandmass(orientation, landmass));
}

function readLayoutBounds(map: MapState): MapBounds | null {
  const landmasses = readScreenLandmasses(map);
  const bounds = landmasses.reduce<MapBounds | null>((current, landmass) => {
    const next = {
      minX: landmass.x - landmass.width / 2,
      maxX: landmass.x + landmass.width / 2,
      minY: landmass.y - landmass.height / 2,
      maxY: landmass.y + landmass.height / 2
    };
    return current
      ? {
          minX: Math.min(current.minX, next.minX),
          maxX: Math.max(current.maxX, next.maxX),
          minY: Math.min(current.minY, next.minY),
          maxY: Math.max(current.maxY, next.maxY)
        }
      : next;
  }, null);
  if (!bounds) {
    return null;
  }

  const padding = Math.max(bounds.maxX - bounds.minX, bounds.maxY - bounds.minY) * 0.08;
  return {
    minX: bounds.minX - padding,
    maxX: bounds.maxX + padding,
    minY: bounds.minY - padding,
    maxY: bounds.maxY + padding
  };
}

function isUsableLandmass(landmass: MapLandmass): boolean {
  return Number.isFinite(landmass.x) &&
    Number.isFinite(landmass.y) &&
    Number.isFinite(landmass.width) &&
    Number.isFinite(landmass.height) &&
    landmass.width > 0 &&
    landmass.height > 0;
}

function landmassBounds(landmass: MapLandmass): MapBounds {
  return {
    minX: landmass.x - landmass.width / 2,
    maxX: landmass.x + landmass.width / 2,
    minY: landmass.y - landmass.height / 2,
    maxY: landmass.y + landmass.height / 2
  };
}

function boundsIntersect(left: MapBounds, right: MapBounds, padding: number): boolean {
  return left.minX - padding <= right.maxX &&
    left.maxX + padding >= right.minX &&
    left.minY - padding <= right.maxY &&
    left.maxY + padding >= right.minY;
}

function hashText(value: string): number {
  let hash = 2166136261;
  for (let index = 0; index < value.length; index += 1) {
    hash ^= value.charCodeAt(index);
    hash = Math.imul(hash, 16777619);
  }

  return Math.abs(hash);
}

function islandClipPath(seed: number): string {
  const points: string[] = [];
  const count = 18;
  for (let index = 0; index < count; index += 1) {
    const angle = (Math.PI * 2 * index) / count;
    const wobble = 0.76 +
      (Math.sin(seed * 0.017 + index * 1.91) * 0.12) +
      (Math.cos(seed * 0.031 + index * 0.73) * 0.08);
    const x = 50 + Math.cos(angle) * 49 * wobble;
    const y = 50 + Math.sin(angle) * 47 * wobble;
    points.push(`${Math.max(3, Math.min(97, x)).toFixed(1)}% ${Math.max(3, Math.min(97, y)).toFixed(1)}%`);
  }

  return `polygon(${points.join(', ')})`;
}

function clusterLandmasses(landmasses: MapLandmass[]): RenderedLandmass[] {
  const remaining = landmasses.map((landmass) => ({
    landmass,
    bounds: landmassBounds(landmass)
  }));
  const rendered: RenderedLandmass[] = [];

  while (remaining.length > 0) {
    const first = remaining.shift();
    if (!first) {
      break;
    }

    const group = [first.landmass];
    let bounds = first.bounds;
    let changed = true;
    while (changed) {
      changed = false;
      for (let index = remaining.length - 1; index >= 0; index -= 1) {
        const candidate = remaining[index];
        const padding = Math.max(candidate.landmass.width, candidate.landmass.height, bounds.maxX - bounds.minX, bounds.maxY - bounds.minY) * 0.18;
        if (!boundsIntersect(bounds, candidate.bounds, padding)) {
          continue;
        }

        group.push(candidate.landmass);
        bounds = {
          minX: Math.min(bounds.minX, candidate.bounds.minX),
          maxX: Math.max(bounds.maxX, candidate.bounds.maxX),
          minY: Math.min(bounds.minY, candidate.bounds.minY),
          maxY: Math.max(bounds.maxY, candidate.bounds.maxY)
        };
        remaining.splice(index, 1);
        changed = true;
      }
    }

    const primary = group[0];
    if (!primary) {
      continue;
    }

    const seed = hashText(group.map((landmass) => landmass.name).join('|'));
    rendered.push({
      name: group.length > 1 ? `Island ${rendered.length + 1}` : primary.name,
      kind: group.length > 1 ? 'island-cluster' : primary.kind,
      x: (bounds.minX + bounds.maxX) / 2,
      y: (bounds.minY + bounds.maxY) / 2,
      width: bounds.maxX - bounds.minX,
      height: bounds.maxY - bounds.minY,
      rotation: group.length > 1 ? 0 : primary.rotation ?? 0,
      seed,
      parts: group.length
    });
  }

  return rendered;
}

function clampBounds(bounds: MapBounds, container: MapBounds): MapBounds {
  const width = bounds.maxX - bounds.minX;
  const height = bounds.maxY - bounds.minY;
  let minX = bounds.minX;
  let minY = bounds.minY;
  if (minX < container.minX) {
    minX = container.minX;
  }
  if (minX + width > container.maxX) {
    minX = container.maxX - width;
  }
  if (minY < container.minY) {
    minY = container.minY;
  }
  if (minY + height > container.maxY) {
    minY = container.maxY - height;
  }

  return {
    minX: Math.max(container.minX, minX),
    maxX: Math.min(container.maxX, minX + width),
    minY: Math.max(container.minY, minY),
    maxY: Math.min(container.maxY, minY + height)
  };
}

function applyViewState(bounds: MapBounds | null, container: MapBounds | null, viewState: MapViewState): MapBounds | null {
  if (!bounds) {
    return null;
  }

  const zoomScale = 1 / Math.max(1, viewState.zoom);
  const baseWidth = bounds.maxX - bounds.minX;
  const baseHeight = bounds.maxY - bounds.minY;
  const width = baseWidth * zoomScale;
  const height = baseHeight * zoomScale;
  const centerX = (bounds.minX + bounds.maxX) / 2 + (viewState.panX * width * 0.25);
  const centerY = (bounds.minY + bounds.maxY) / 2 + (viewState.panY * height * 0.25);
  const next = {
    minX: centerX - width / 2,
    maxX: centerX + width / 2,
    minY: centerY - height / 2,
    maxY: centerY + height / 2
  };

  return container ? clampBounds(next, container) : next;
}

function hasTileMap(map: MapState): boolean {
  const world = readWorldBounds(map);
  return world !== null &&
    typeof map.info.maxZoom === 'number' &&
    map.info.maxZoom >= 0;
}

function readBaseViewBounds(map: MapState): MapBounds | null {
  const world = readWorldBounds(map);
  if (hasTileMap(map)) {
    return readIslandBounds(map) ?? world;
  }

  return readLayoutBounds(map) ?? readIslandBounds(map) ?? world;
}

function readViewBounds(map: MapState, viewState: MapViewState): MapBounds | null {
  const world = readWorldBounds(map);
  const layout = hasTileMap(map) ? null : readLayoutBounds(map);
  const container = hasTileMap(map) ? world : layout ?? readIslandBounds(map) ?? world;
  return applyViewState(readBaseViewBounds(map), container, viewState);
}

function zoomViewStateAtCenter(map: MapState, state: MapViewState, requestedZoom: number): MapViewState {
  const zoom = Math.max(1, Math.min(MAX_INTERACTION_ZOOM, requestedZoom));
  if (zoom === 1) {
    return { zoom, panX: 0, panY: 0 };
  }

  const baseBounds = readBaseViewBounds(map);
  const currentBounds = readViewBounds(map, state);
  if (!baseBounds || !currentBounds) {
    return { ...state, zoom };
  }

  const baseWidth = baseBounds.maxX - baseBounds.minX;
  const baseHeight = baseBounds.maxY - baseBounds.minY;
  if (baseWidth <= 0 || baseHeight <= 0) {
    return { ...state, zoom };
  }

  const nextWidth = baseWidth / zoom;
  const nextHeight = baseHeight / zoom;
  const baseCenterX = (baseBounds.minX + baseBounds.maxX) / 2;
  const baseCenterY = (baseBounds.minY + baseBounds.maxY) / 2;
  const currentCenterX = (currentBounds.minX + currentBounds.maxX) / 2;
  const currentCenterY = (currentBounds.minY + currentBounds.maxY) / 2;

  return {
    zoom,
    panX: (currentCenterX - baseCenterX) / (nextWidth * 0.25),
    panY: (currentCenterY - baseCenterY) / (nextHeight * 0.25)
  };
}

function readTileVersion(map: MapState): string {
  const generation = map.info.generation;
  if (generation && typeof generation === 'object' && 'generatedAt' in generation) {
    const generatedAt = (generation as { generatedAt?: unknown }).generatedAt;
    if (typeof generatedAt === 'string' && generatedAt.length > 0) {
      return generatedAt;
    }
  }

  return [
    map.info.worldMinX,
    map.info.worldMaxX,
    map.info.worldMinY,
    map.info.worldMaxY,
    map.info.maxZoom
  ].join(':');
}

function renderTileLayer(map: MapState, viewBounds: MapBounds | null): HTMLElement | null {
  const maxZoom = map.info.maxZoom;
  if (typeof maxZoom !== 'number' || maxZoom < 0) {
    return null;
  }

  const zoom = Math.min(maxZoom, 4);
  const tileCount = 2 ** zoom;
  const tileVersion = encodeURIComponent(readTileVersion(map));
  const layer = el('div', { className: 'map-tile-layer', attrs: { 'aria-hidden': 'true' } });
  layer.dataset.tileKey = `${zoom}:${tileVersion}:${tileCount}`;
  layer.style.gridTemplateColumns = `repeat(${tileCount}, 1fr)`;
  layer.style.gridTemplateRows = `repeat(${tileCount}, 1fr)`;
  positionTileLayer(layer, map, viewBounds);

  for (let y = 0; y < tileCount; y += 1) {
    for (let x = 0; x < tileCount; x += 1) {
      const image = el('img', { attrs: { src: `/api/v1/map/tiles/${zoom}/${x}-${y}.png?v=${tileVersion}`, alt: '', draggable: 'false' } });
      image.loading = 'eager';
      layer.append(image);
    }
  }

  return layer;
}

function positionTileLayer(layer: HTMLElement, map: MapState, viewBounds: MapBounds | null): void {
  const world = readWorldBounds(map);
  if (world && viewBounds) {
    const worldWidth = world.maxX - world.minX;
    const worldHeight = world.maxY - world.minY;
    const viewWidth = viewBounds.maxX - viewBounds.minX;
    const viewHeight = viewBounds.maxY - viewBounds.minY;
    layer.style.left = `${-((viewBounds.minX - world.minX) / viewWidth) * 100}%`;
    layer.style.top = `${-((viewBounds.minY - world.minY) / viewHeight) * 100}%`;
    layer.style.width = `${(worldWidth / viewWidth) * 100}%`;
    layer.style.height = `${(worldHeight / viewHeight) * 100}%`;
  }
}

function renderLayoutLayer(map: MapState, viewBounds: MapBounds | null): HTMLElement | null {
  const landmasses = readScreenLandmasses(map);
  if (landmasses.length === 0 || !viewBounds) {
    return null;
  }

  const layer = el('div', { className: 'map-layout-layer', attrs: { 'aria-hidden': 'true' } });
  const renderedLandmasses = clusterLandmasses(landmasses);
  const viewWidth = viewBounds.maxX - viewBounds.minX;
  const viewHeight = viewBounds.maxY - viewBounds.minY;
  for (const landmass of renderedLandmasses) {
    const shape = el('span', { className: `map-landmass map-landmass--${landmass.kind}` });
    shape.style.left = `${((landmass.x - landmass.width / 2 - viewBounds.minX) / viewWidth) * 100}%`;
    shape.style.top = `${((landmass.y - landmass.height / 2 - viewBounds.minY) / viewHeight) * 100}%`;
    shape.style.width = `${(landmass.width / viewWidth) * 100}%`;
    shape.style.height = `${(landmass.height / viewHeight) * 100}%`;
    shape.style.transform = `rotate(${landmass.rotation ?? 0}deg)`;
    shape.style.clipPath = islandClipPath(landmass.seed);
    shape.style.setProperty('--island-parts', String(landmass.parts));
    layer.append(shape);
  }

  return layer;
}

function renderMapControls(
  map: MapState,
  getViewState: () => MapViewState,
  onChange: (nextState: MapViewState) => void
): HTMLElement {
  const controls = el('div', { className: 'map-controls', attrs: { 'aria-label': 'Map controls' } });

  function control(label: string, text: string, update: (state: MapViewState) => MapViewState): HTMLButtonElement {
    const button = el('button', { text, attrs: { type: 'button', 'aria-label': label, title: label } });
    button.addEventListener('click', () => onChange(update(getViewState())));
    return button;
  }

  append(
    controls,
    control('Zoom in', '+', (state) => zoomViewStateAtCenter(map, state, state.zoom * 1.5)),
    control('Zoom out', '−', (state) => zoomViewStateAtCenter(map, state, state.zoom / 1.5))
  );
  return controls;
}

function summarizeEntities(points: LayerPoint[]): EntityFilter[] {
  const entities = new Map<string, EntityFilter>();
  for (const point of points) {
    const existing = entities.get(point.key);
    if (existing) {
      existing.count += 1;
      continue;
    }

    entities.set(point.key, {
      key: point.key,
      label: point.name || titleFromKind(point.kind),
      kind: point.kind,
      count: 1,
      iconUrl: point.iconUrl
    });
  }

  return Array
    .from(entities.values())
    .sort((left, right) => left.label.localeCompare(right.label));
}

function isEntityEnabled(filters: MapFilterState, key: string): boolean {
  return filters.entities[key] !== false;
}

function shouldShowPoint(point: LayerPoint, filters: MapFilterState, map: MapState): boolean {
  return isFocusedLayerKind(point.kind) &&
    hasRenderableMapMarker(point) &&
    filters.layers[point.kind] &&
    isEntityEnabled(filters, point.key) &&
    isUsablePoint(point, map);
}

function hasRenderableMapMarker(point: LayerPoint): boolean {
  return point.kind !== 'resource' || point.iconUrl !== null;
}

function groupFilterCounts(points: LayerPoint[], filters: MapFilterState, kind: LayerKind): { visible: number; total: number } {
  const group = points.filter((point) => point.kind === kind);
  return {
    visible: group.filter((point) => isEntityEnabled(filters, point.key)).length,
    total: group.length
  };
}

function syncLayerFromEntityFilters(filters: MapFilterState, kind: LayerKind, entities: EntityFilter[]): void {
  filters.layers[kind] = entities.some((entity) => isEntityEnabled(filters, entity.key));
}

function renderFilterIcon(entity: EntityFilter, className: string): HTMLElement {
  if (entity.iconUrl) {
    const image = el('img', {
      className,
      attrs: {
        src: entity.iconUrl,
        alt: `${entity.label} icon`,
        loading: 'lazy',
        decoding: 'async'
      }
    });
    image.addEventListener('error', () => {
      if (entity.kind === 'resource') {
        image.remove();
        return;
      }

      image.replaceWith(el('span', {
        className: `${className} map-filter-icon--fallback map-filter-icon--${entity.kind}`,
        attrs: { 'aria-hidden': 'true' }
      }));
    }, { once: true });
    return image;
  }

  return el('span', {
    className: `${className} map-filter-icon--fallback map-filter-icon--${entity.kind}`,
    attrs: { 'aria-hidden': 'true' }
  });
}

type MapFilterChangeScope = 'panel' | 'markers';

type MapFilterPanel = {
  element: HTMLElement;
  // Brings the panel in line with the points on the map now, keeping every control that still applies (and its focus).
  update: (points: LayerPoint[]) => void;
};

type EntityRow = {
  element: HTMLLabelElement;
  checkbox: HTMLInputElement;
  count: HTMLElement;
};

type GroupView = {
  element: HTMLElement;
  // The entities of this kind now; the handlers read them when they run, not when the group was built.
  entities: EntityFilter[];
  layerCheckbox: HTMLInputElement;
  counts: HTMLElement;
  expand: HTMLButtonElement;
  list: HTMLElement;
  listSlots: ReturnType<typeof createSlotList>;
  rows: Map<string, EntityRow>;
};

// Built once per map surface and then patched: a poll that brings a new creature, or a click on a checkbox, updates the
// rows that changed and leaves every other control (the one with keyboard focus, the search text) where it is.
function createMapFilterPanel(filters: MapFilterState, onChange: (scope: MapFilterChangeScope) => void): MapFilterPanel {
  let entities: EntityFilter[] = [];
  let latestPoints: LayerPoint[] = [];
  const panel = el('aside', { className: 'map-filter-panel', attrs: { 'aria-label': 'Map filters' } });
  const panelSlots = createSlotList(panel);
  const groups = new Map<LayerKind, GroupView>();

  const search = el('input', {
    attrs: {
      type: 'search',
      'aria-label': 'Filter map entities',
      placeholder: 'Filter entities...'
    }
  });
  search.value = filters.search;
  search.addEventListener('input', () => {
    filters.search = search.value;
    onChange('panel');
  });

  const selectAll = el('button', {
    className: 'map-filter-bulk',
    text: 'Select all',
    attrs: { type: 'button', 'aria-label': 'Select all map filters' }
  });
  selectAll.addEventListener('click', () => {
    for (const kind of LAYER_ORDER) {
      filters.layers[kind] = true;
    }
    for (const entity of entities) {
      filters.entities[entity.key] = true;
    }
    onChange('panel');
  });
  const clearAll = el('button', {
    className: 'map-filter-bulk',
    text: 'Clear',
    attrs: { type: 'button', 'aria-label': 'Clear all map filters' }
  });
  clearAll.addEventListener('click', () => {
    for (const kind of LAYER_ORDER) {
      filters.layers[kind] = false;
    }
    for (const entity of entities) {
      filters.entities[entity.key] = false;
    }
    onChange('panel');
  });
  const searchBar = el('div', { className: 'map-filter-search' }, search, selectAll, clearAll);

  function buildGroup(kind: LayerKind): GroupView {
    const element = el('section', { className: 'map-filter-group' });
    const layerCheckbox = el('input', {
      attrs: { type: 'checkbox', 'aria-label': `Toggle ${layerLabel(kind)}` }
    }) as HTMLInputElement;
    const counts = el('small');
    const expand = el('button', { className: 'map-filter-expand', attrs: { type: 'button' } });
    const list = el('div', { className: 'map-filter-entities' });
    const view: GroupView = {
      element,
      entities: [],
      layerCheckbox,
      counts,
      expand,
      list,
      listSlots: createSlotList(list),
      rows: new Map()
    };

    layerCheckbox.addEventListener('change', () => {
      const next = layerCheckbox.checked;
      filters.layers[kind] = next;
      for (const entity of view.entities) {
        filters.entities[entity.key] = next;
      }
      onChange('panel');
    });
    expand.addEventListener('click', () => {
      filters.expanded[kind] = !filters.expanded[kind];
      onChange('panel');
    });

    append(
      element,
      el('div', { className: 'map-filter-group-row' },
        layerCheckbox,
        el('span', { className: `map-filter-type-icon map-filter-type-icon--${kind}`, attrs: { 'aria-hidden': 'true' } }),
        el('strong', { text: layerLabel(kind) }),
        counts,
        expand
      )
    );
    return view;
  }

  function buildRow(kind: LayerKind, view: GroupView, entity: EntityFilter): Node {
    const checkbox = el('input', {
      attrs: { type: 'checkbox', 'aria-label': `Toggle ${entity.label}` }
    }) as HTMLInputElement;
    checkbox.addEventListener('change', () => {
      filters.entities[entity.key] = checkbox.checked;
      syncLayerFromEntityFilters(filters, kind, view.entities);
      onChange('panel');
    });
    const count = el('small');
    const element = el('label', { className: 'map-filter-entity' },
      checkbox,
      renderFilterIcon(entity, 'map-filter-entity-icon'),
      el('span', { text: entity.label }),
      count
    );
    view.rows.set(entity.key, { element, checkbox, count });
    return element;
  }

  function updateGroup(kind: LayerKind, view: GroupView, groupEntities: EntityFilter[], query: string): void {
    view.entities = groupEntities;
    const counts = groupFilterCounts(latestPoints, filters, kind);
    const enabledEntities = groupEntities.filter((entity) => isEntityEnabled(filters, entity.key)).length;
    const allEntitiesEnabled = enabledEntities === groupEntities.length;
    view.layerCheckbox.checked = allEntitiesEnabled;
    view.layerCheckbox.indeterminate = enabledEntities > 0 && !allEntitiesEnabled;
    setText(view.counts, `${counts.visible}/${counts.total}`);
    const expanded = filters.expanded[kind];
    setText(view.expand, expanded ? '−' : '+');
    view.expand.setAttribute('aria-label', `${expanded ? 'Collapse' : 'Expand'} ${layerLabel(kind)}`);

    if (!expanded) {
      view.list.remove();
      return;
    }

    const filteredEntities = query.length > 0
      ? groupEntities.filter((entity) => normalizeEntityText(entity.label).includes(query))
      : groupEntities;
    const shown = new Set(filteredEntities.map((entity) => entity.key));
    for (const key of Array.from(view.rows.keys())) {
      if (!shown.has(key)) {
        view.rows.delete(key);
      }
    }

    view.listSlots.sync(filteredEntities.map((entity): Slot => ({
      key: entity.key,
      signature: `${entity.label}|${entity.iconUrl ?? ''}`,
      build: () => buildRow(kind, view, entity)
    })));
    for (const entity of filteredEntities) {
      const row = view.rows.get(entity.key);
      if (row) {
        row.checkbox.checked = isEntityEnabled(filters, entity.key);
        setText(row.count, entity.count > 1 ? String(entity.count) : '');
        row.count.hidden = entity.count <= 1;
      }
    }

    if (view.list.parentElement !== view.element) {
      view.element.append(view.list);
    }
  }

  return {
    element: panel,
    update: (points) => {
      latestPoints = points;
      entities = summarizeEntities(points);
      for (const entity of entities) {
        if (typeof filters.entities[entity.key] !== 'boolean') {
          filters.entities[entity.key] = filters.layers[entity.kind] !== false;
        }
      }

      const query = normalizeEntityText(filters.search);
      const slots: Slot[] = [{ key: 'search', signature: '', build: () => searchBar }];
      const present: Array<{ kind: LayerKind; groupEntities: EntityFilter[] }> = [];
      for (const kind of LAYER_ORDER) {
        const groupEntities = entities.filter((entity) => entity.kind === kind);
        if (groupEntities.length === 0) {
          groups.delete(kind);
          continue;
        }

        present.push({ kind, groupEntities });
        slots.push({
          key: kind,
          signature: '',
          build: () => {
            const view = groups.get(kind) ?? buildGroup(kind);
            groups.set(kind, view);
            return view.element;
          }
        });
      }

      panelSlots.sync(slots);
      for (const { kind, groupEntities } of present) {
        const view = groups.get(kind);
        if (view) {
          updateGroup(kind, view, groupEntities, query);
        }
      }
    }
  };
}

function setText(target: HTMLElement, text: string): void {
  if (target.textContent !== text) {
    target.textContent = text;
  }
}

function renderMapSurface(
  map: MapState,
  points: LayerPoint[],
  filters: MapFilterState,
  viewState: MapViewState,
  getViewState: () => MapViewState,
  onFilterChange: (scope: MapFilterChangeScope) => void,
  onViewChange: (nextState: MapViewState) => void
): HTMLElement {
  let dragStart: { pointerId: number; x: number; y: number; width: number; height: number; state: MapViewState } | null = null;
  const viewBounds = readViewBounds(map, viewState);
  const tileLayer = renderTileLayer(map, viewBounds);
  const layoutLayer = tileLayer ? null : renderLayoutLayer(map, viewBounds);
  const surface = el('div', {
    className: `map-surface${layoutLayer ? ' map-surface--layout' : ''}`,
    attrs: { 'aria-label': 'Live operational map' }
  });
  if (viewBounds) {
    surface.style.aspectRatio = `${viewBounds.maxX - viewBounds.minX} / ${viewBounds.maxY - viewBounds.minY}`;
  }
  const filterToggle = el('button', {
    className: 'map-filter-toggle',
    attrs: {
      type: 'button',
      'aria-label': 'Show map filters',
      'aria-expanded': 'false'
    }
  });
  const filterPanel = createMapFilterPanel(filters, (scope) => handleFilterPanelChange(scope));
  const state: SurfaceState = { markers: new Map(), rovingKey: null, points, map, viewState, panel: filterPanel };
  surfaceStates.set(surface, state);
  filterPanel.update(points);

  function updateFilterToggleState(): void {
    filterToggle.classList.toggle('map-filter-toggle--active', filters.panelOpen);
    filterToggle.textContent = filters.panelOpen ? 'Hide filters' : 'Filters';
    filterToggle.setAttribute('aria-label', filters.panelOpen ? 'Hide map filters' : 'Show map filters');
    filterToggle.setAttribute('aria-expanded', filters.panelOpen ? 'true' : 'false');
  }

  function handleFilterPanelChange(scope: MapFilterChangeScope): void {
    if (scope === 'panel') {
      // The panel patches itself in place, so the control that was just used keeps keyboard focus.
      filterPanel.update(state.points);
      renderMapMarkers(surface, state.map, state.points, filters, readViewBounds(state.map, state.viewState), state.viewState);
      return;
    }

    onFilterChange(scope);
  }

  function syncFilterPanelVisibility(): void {
    if (filters.panelOpen) {
      if (filterPanel.element.parentElement !== surface) {
        filterPanel.update(state.points);
        surface.append(filterPanel.element);
      }
    } else {
      filterPanel.element.remove();
    }

    updateFilterToggleState();
  }

  filterToggle.addEventListener('click', () => {
    filters.panelOpen = !filters.panelOpen;
    syncFilterPanelVisibility();
  });
  updateFilterToggleState();
  append(
    surface,
    layoutLayer ?? tileLayer,
    el('div', { className: 'map-grid', attrs: { 'aria-hidden': 'true' } }),
    renderMapControls(map, getViewState, onViewChange),
    filterToggle,
    filters.panelOpen ? filterPanel.element : null
  );

  function handleDragMove(event: PointerEvent): void {
    if (!dragStart || dragStart.pointerId !== event.pointerId) {
      return;
    }

    const deltaX = event.clientX - dragStart.x;
    const deltaY = event.clientY - dragStart.y;
    onViewChange({
      ...dragStart.state,
      panX: dragStart.state.panX - (deltaX / dragStart.width) * 4,
      panY: dragStart.state.panY - (deltaY / dragStart.height) * 4
    });
  }

  function stopDrag(event: PointerEvent): void {
    if (!dragStart || dragStart.pointerId !== event.pointerId) {
      return;
    }

    dragStart = null;
    surface.classList.remove('map-surface--dragging');
    window.removeEventListener('pointermove', handleDragMove);
    window.removeEventListener('pointerup', stopDrag);
    window.removeEventListener('pointercancel', stopDrag);
    if (surface.hasPointerCapture(event.pointerId)) {
      surface.releasePointerCapture(event.pointerId);
    }
  }

  surface.addEventListener('pointerdown', (event) => {
    if (event.button !== 0) {
      return;
    }

    const target = event.target as HTMLElement | null;
    if (target?.closest('.map-controls, .map-filter-panel, .map-filter-toggle')) {
      return;
    }

    event.preventDefault();
    dragStart = {
      pointerId: event.pointerId,
      x: event.clientX,
      y: event.clientY,
      width: Math.max(1, surface.clientWidth),
      height: Math.max(1, surface.clientHeight),
      state: getViewState()
    };
    surface.setPointerCapture(event.pointerId);
    surface.classList.add('map-surface--dragging');
    window.addEventListener('pointermove', handleDragMove);
    window.addEventListener('pointerup', stopDrag);
    window.addEventListener('pointercancel', stopDrag);
  });

  surface.addEventListener('wheel', (event) => {
    const target = event.target as HTMLElement | null;
    if (target?.closest('.map-controls, .map-filter-panel, .map-filter-toggle')) {
      return;
    }

    event.preventDefault();
    const state = getViewState();
    const factor = event.deltaY < 0 ? 1.25 : 0.8;
    onViewChange(zoomViewStateAtCenter(map, state, state.zoom * factor));
  });

  // Arrow keys move between the markers; only the current one is a tab stop, so Tab passes over the rest.
  surface.addEventListener('focusin', (event) => {
    const marker = (event.target as HTMLElement | null)?.closest<HTMLElement>('.map-marker');
    if (marker) {
      setRovingMarker(surface, marker);
    }
  });
  surface.addEventListener('keydown', (event) => {
    const marker = (event.target as HTMLElement | null)?.closest<HTMLElement>('.map-marker');
    if (!marker) {
      return;
    }

    const markers = Array.from(surface.querySelectorAll<HTMLElement>('.map-marker:not([hidden])'));
    const index = markers.indexOf(marker);
    let next: HTMLElement | undefined;
    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') {
      next = markers[(index + 1) % markers.length];
    } else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') {
      next = markers[(index - 1 + markers.length) % markers.length];
    } else if (event.key === 'Home') {
      next = markers[0];
    } else if (event.key === 'End') {
      next = markers[markers.length - 1];
    }

    if (next) {
      event.preventDefault();
      next.focus();
    }
  });

  renderMapMarkers(surface, map, points, filters, viewBounds, viewState);

  return surface;
}

// What a map surface keeps between polls. The surface and its markers are patched, never rebuilt.
type SurfaceState = {
  markers: Map<string, HTMLElement>;
  // The marker that is the tab stop (and where the arrow keys continue from).
  rovingKey: string | null;
  points: LayerPoint[];
  map: MapState;
  viewState: MapViewState;
  panel: MapFilterPanel;
};

const surfaceStates = new WeakMap<HTMLElement, SurfaceState>();

function setRovingMarker(surface: HTMLElement, current: HTMLElement | undefined): void {
  const state = surfaceStates.get(surface);
  if (state) {
    state.rovingKey = current?.dataset.markerKey ?? null;
  }

  for (const marker of surface.querySelectorAll<HTMLElement>('.map-marker')) {
    marker.tabIndex = marker === current ? 0 : -1;
  }
}

// A marker is created once per point and then moved, so the one with keyboard focus is still there after a poll.
function createMapMarker(point: LayerPoint, key: string): HTMLElement {
  const marker = el('span', {
    className: `map-marker map-marker--${point.kind}${point.iconUrl ? ' map-marker--icon' : ''}`,
    attrs: { role: 'img', tabindex: '-1', 'data-marker-key': key }
  });
  const markerIcon = point.iconUrl
    ? el('img', { attrs: { src: point.iconUrl, alt: `${point.name} icon`, loading: 'lazy', decoding: 'async' } })
    : null;
  markerIcon?.addEventListener('load', () => {
    if (markerIcon.naturalWidth > 0) {
      marker.classList.add('map-marker--image-ready');
    }
  }, { once: true });
  markerIcon?.addEventListener('error', () => {
    if (point.kind === 'resource') {
      marker.remove();
      return;
    }

    marker.classList.remove('map-marker--icon');
    marker.classList.remove('map-marker--image-ready');
    markerIcon.remove();
  }, { once: true });
  if (markerIcon?.complete && markerIcon.naturalWidth > 0) {
    marker.classList.add('map-marker--image-ready');
  }
  append(
    marker,
    markerIcon,
    el('span', { className: 'sr-only', text: point.name })
  );
  return marker;
}

function placeMapMarker(
  marker: HTMLElement,
  point: LayerPoint,
  orientation: MapOrientation,
  viewBounds: MapBounds | null,
  iconSize: number
): void {
  // A downed player is told apart by the label as well as by the colour.
  const down = point.kind === 'player' && point.alive === false;
  const screen = worldToScreen(orientation, point.x, point.y);
  const left = viewBounds
    ? ((screen.u - viewBounds.minX) / (viewBounds.maxX - viewBounds.minX)) * 100
    : 50 + screen.u / 20;
  const top = viewBounds
    ? ((screen.v - viewBounds.minY) / (viewBounds.maxY - viewBounds.minY)) * 100
    : 50 - screen.v / 20;
  // Only a player is worth a mark at the edge; anything else there would look like it stands at the edge.
  const outside = left < 0 || left > 100 || top < 0 || top > 100;
  const pinned = outside && point.kind === 'player';
  marker.hidden = outside && !pinned;
  marker.classList.toggle('map-marker--outside', pinned);
  const label = `${point.name}${down ? ' (down)' : ''}${pinned ? ' (outside this view)' : ''} ${pointCoordinates(point)}`;
  marker.setAttribute('title', label);
  marker.setAttribute('aria-label', label);
  marker.setAttribute('data-label', point.name);
  marker.setAttribute('data-coordinates', pointCoordinates(point));
  marker.classList.toggle('map-marker--down', point.alive === false);
  const name = marker.querySelector<HTMLElement>('.sr-only');
  if (name && name.textContent !== point.name) {
    name.textContent = point.name;
  }

  if (point.iconUrl) {
    // Ship pictures are detailed drawings, which say nothing at the size of the plain symbols.
    const size = point.iconUrl.includes('/ships/') ? iconSize * 2 : iconSize;
    marker.style.setProperty('--map-marker-icon-size', `${size}px`);
  }

  marker.style.left = `${pinned ? Math.max(1.5, Math.min(98.5, left)) : left}%`;
  marker.style.top = `${pinned ? Math.max(1.5, Math.min(98.5, top)) : top}%`;
}

function renderMapMarkers(
  surface: HTMLElement,
  map: MapState,
  points: LayerPoint[],
  filters: MapFilterState,
  viewBounds: MapBounds | null,
  viewState: MapViewState
): void {
  const state = surfaceStates.get(surface);
  if (!state) {
    return;
  }

  state.points = points;
  state.map = map;
  state.viewState = viewState;
  surface.querySelectorAll('.map-empty').forEach((node) => node.remove());
  const visiblePoints = points.filter((point) => shouldShowPoint(point, filters, map));
  const orientation = mapOrientation(map);
  const iconSize = markerIconSize(viewState);

  // Two points can share an identity (same kind, name and cell); the occurrence number keeps each on its own marker.
  const seen = new Map<string, number>();
  const wanted = visiblePoints.map((point) => {
    const base = storedPointKey(point);
    const occurrence = seen.get(base) ?? 0;
    seen.set(base, occurrence + 1);
    return { point, key: occurrence === 0 ? base : `${base}#${occurrence}` };
  });

  const wantedKeys = new Set(wanted.map((entry) => entry.key));
  for (const [key, marker] of Array.from(state.markers)) {
    if (!wantedKeys.has(key)) {
      marker.remove();
      state.markers.delete(key);
    }
  }

  for (const { point, key } of wanted) {
    let marker = state.markers.get(key);
    if (!marker) {
      marker = createMapMarker(point, key);
      state.markers.set(key, marker);
      surface.append(marker);
    }

    placeMapMarker(marker, point, orientation, viewBounds, iconSize);
  }

  const current = Array.from(surface.querySelectorAll<HTMLElement>('.map-marker:not([hidden])'));
  setRovingMarker(surface, current.find((marker) => marker.dataset.markerKey === state.rovingKey) ?? current[0]);

  if (visiblePoints.length === 0) {
    append(surface, el('p', { className: 'map-empty', text: points.length > 0 ? 'All map layers hidden.' : 'No live map points returned by WindrosePlus.' }));
  }
}

function markerIconSize(viewState: MapViewState): number {
  const zoom = Math.max(1, viewState.zoom);
  if (zoom < 1.35) {
    return 14;
  }
  if (zoom < 2.25) {
    return 18;
  }
  if (zoom < 4) {
    return 22;
  }

  return 26;
}

function syncMapViewport(
  surface: HTMLElement,
  map: MapState,
  viewState: MapViewState,
  points: LayerPoint[],
  filters: MapFilterState
): void {
  const viewBounds = readViewBounds(map, viewState);
  if (viewBounds) {
    surface.style.aspectRatio = `${viewBounds.maxX - viewBounds.minX} / ${viewBounds.maxY - viewBounds.minY}`;
  }

  const nextTileLayer = renderTileLayer(map, viewBounds);
  const existingTileLayer = surface.querySelector<HTMLElement>('.map-tile-layer');
  if (nextTileLayer) {
    if (existingTileLayer && existingTileLayer.dataset.tileKey === nextTileLayer.dataset.tileKey) {
      positionTileLayer(existingTileLayer, map, viewBounds);
    } else if (existingTileLayer) {
      existingTileLayer.replaceWith(nextTileLayer);
    } else {
      surface.prepend(nextTileLayer);
    }
  } else {
    existingTileLayer?.remove();
  }

  const hasLayoutLayer = !nextTileLayer && Array.isArray(map.layout?.landmasses) && map.layout.landmasses.some(isUsableLandmass);
  surface.classList.toggle('map-surface--layout', hasLayoutLayer);
  if (hasLayoutLayer) {
    const nextLayoutLayer = renderLayoutLayer(map, viewBounds);
    const existingLayoutLayer = surface.querySelector<HTMLElement>('.map-layout-layer');
    if (nextLayoutLayer && existingLayoutLayer) {
      existingLayoutLayer.replaceWith(nextLayoutLayer);
    } else if (nextLayoutLayer) {
      surface.prepend(nextLayoutLayer);
    } else {
      existingLayoutLayer?.remove();
    }
  } else {
    surface.querySelector<HTMLElement>('.map-layout-layer')?.remove();
  }

  renderMapMarkers(surface, map, points, filters, viewBounds, viewState);
  // New players and creatures reach the filter panel too, without it being rebuilt.
  if (filters.panelOpen) {
    surfaceStates.get(surface)?.panel.update(points);
  }
}

function mapStructureSignature(map: MapState): string {
  return JSON.stringify({
    info: {
      ready: map.info.ready,
      error: map.info.error,
      worldMinX: map.info.worldMinX,
      worldMaxX: map.info.worldMaxX,
      worldMinY: map.info.worldMinY,
      worldMaxY: map.info.worldMaxY,
      orientation: map.info.orientation,
      islandBounds: map.info.islandBounds,
      generation: map.info.generation
    }
  });
}

function isVesselActorName(normalizedName: string): boolean {
  return /\b(?:brig|ketch|sloop|shallow\s*boat|row\s*boat|long\s*boat|boat|raft|frigate|brigantine|galleon|galeon|schooner)\b/.test(normalizedName);
}

function isLooseMapActorName(normalizedName: string): boolean {
  return /\b(?:barrel|box|bucket|chest|crate|equipment|wreck|wreckage|debris|flotsam|loot)\b/.test(normalizedName);
}

function creatureDisplayName(rawName: string): string | null {
  const normalized = normalizeEntityText(rawName);
  const compact = compactEntityText(rawName);
  if (normalized.length <= 1 ||
    compact.includes('aicontrollerbase') ||
    compact.includes('aicontrollerhandyman') ||
    compact.includes('crew') ||
    compact === 'ksant' ||
    compact.includes('mortarman') ||
    compact.includes('mortarjoe') ||
    compact.includes('galenskelton') ||
    compact.includes('galenskeleton') ||
    compact === 'employee') {
    return null;
  }

  if (compact.startsWith('aicontroller')) {
    const stripped = rawName.replace(/^AIController[_\s-]*/i, '');
    return stripped.trim().length > 0 ? humanizeActorName('mob', stripped) : null;
  }

  return humanizeActorName('mob', rawName);
}

function normalizeLayerKind(kind: string, name = ''): LayerKind {
  // A place keeps its kind whatever its name says: "Dead Man's Chest" is not loose loot.
  if (kind.toLowerCase() === 'location') {
    return 'location';
  }

  const normalizedName = normalizeEntityText(name);
  const compactName = normalizedName.replace(/\s+/g, '');
  if (/(?:rich|poor)?\d*cm[a-z]?(?:copper|iron)$/.test(compactName) ||
    /(?:mineral)?(?:copper|iron)\d*$/.test(compactName) ||
    compactName.includes('ancientdebris')) {
    return 'resource';
  }

  if (isVesselActorName(normalizedName)) {
    return 'ship';
  }

  if (isLooseMapActorName(normalizedName)) {
    return 'pickup';
  }

  const normalized = kind.toLowerCase();
  if (normalized === 'player' ||
    normalized === 'mob' ||
    normalized === 'fast-travel' ||
    normalized === 'building' ||
    normalized === 'resource' ||
    normalized === 'location' ||
    normalized === 'pickup' ||
    normalized === 'poi') {
    return normalized;
  }

  if (normalized === 'ship') {
    return 'poi';
  }

  if (normalized.includes('boat') || normalized.includes('brig') || normalized.includes('ketch')) {
    return 'ship';
  }

  if (normalized.includes('bell') || normalized.includes('travel')) {
    return 'fast-travel';
  }

  if (normalized.includes('mineral') || normalized.includes('node') || normalized.includes('ore')) {
    return 'resource';
  }

  return 'poi';
}

function layerLabel(kind: LayerKind): string {
  return {
    player: 'Players',
    mob: 'Creatures',
    ship: 'Ships',
    'fast-travel': 'Fast travel',
    building: 'Buildings',
    resource: 'Resources',
    location: 'Locations',
    pickup: 'Pickups',
    poi: 'POIs'
  }[kind];
}

function normalizeMapPointDisplayNames(points: MapPoint[]): MapPoint[] {
  const normalizedPoints: MapPoint[] = [];
  let factionTownIndex = 0;
  for (const point of points) {
    const rawKind = point.kind || 'poi';
    const kind = normalizeLayerKind(rawKind, point.name);
    const rawKindToken = compactEntityText(rawKind);
    const nameToken = compactEntityText(point.name);
    const isFastTravel = kind === 'fast-travel' ||
      rawKindToken.includes('fasttravel') ||
      rawKindToken.includes('travel') ||
      rawKindToken.includes('bell');
    const isShipArtifact = rawKindToken === 'ship' || kind === 'ship';

    if ((isFastTravel || isShipArtifact) && nameToken === 'c') {
      continue;
    }

    if (isFastTravel) {
      if (nameToken === '02' || nameToken === 'fasttravelbell') {
        normalizedPoints.push({ ...point, kind: 'fast-travel', name: 'Fast Travel Bell' });
        continue;
      }

      if (nameToken === '03' || nameToken === 'factiontown') {
        factionTownIndex += 1;
        normalizedPoints.push({ ...point, kind: 'fast-travel', name: `Faction Town ${factionTownIndex}` });
        continue;
      }
    }

    normalizedPoints.push(point);
  }

  return normalizedPoints;
}

function mapPointToLayer(point: MapPoint, fallbackKind: LayerKind): LayerPoint | null {
  const kind = normalizeLayerKind(point.kind || fallbackKind, point.name);
  const name = kind === 'mob'
    ? creatureDisplayName(point.name)
    : humanizeActorName(kind, point.name);
  if (!name) {
    return null;
  }

  return {
    name,
    kind,
    key: entityKey(kind, name),
    iconUrl: point.icon && point.icon.trim().length > 0
      ? point.icon
      : resolveIconUrl(kind, point.name),
    x: point.x,
    y: point.y,
    z: point.z
  };
}

function isLayerPoint(point: LayerPoint | null): point is LayerPoint {
  return point !== null;
}

function renderMapSummary(map: MapState, points: LayerPoint[]): HTMLElement {
  const summary = el('section', { className: 'map-summary', attrs: { 'aria-label': 'Map summary' } });
  const focusedPoints = points.filter((point) => isFocusedLayerKind(point.kind));
  const players = focusedPoints.filter((point) => point.kind === 'player').length;
  const ships = focusedPoints.filter((point) => point.kind === 'ship').length;
  const actors = focusedPoints.filter((point) => point.kind !== 'player').length;
  append(
    summary,
    el('span', { className: `status-chip ${map.info.ready ? 'status-chip--ok' : 'status-chip--warn'}`, text: map.info.ready ? 'Ready' : 'Not ready' }),
    el('span', { text: `${players} ${players === 1 ? 'player' : 'players'}` }),
    el('span', { text: `${ships} ${ships === 1 ? 'ship' : 'ships'}` }),
    el('span', { text: `${actors} ${actors === 1 ? 'actor' : 'actors'}` }),
    map.info.error ? el('span', { className: 'status-chip status-chip--warn', text: map.info.error }) : null
  );
  return summary;
}

function unsupportedOrientationMessage(map: MapState): string {
  const raw = typeof map.info.orientation === 'string' ? map.info.orientation.slice(0, 64) : typeof map.info.orientation;
  return map.info.error ??
    `Map tiles use an unsupported orientation (${raw}). Update WRSM or regenerate the map with a matching WindrosePlus version.`;
}

function renderMapData(
  map: MapState,
  points: LayerPoint[],
  filters: MapFilterState,
  viewState: MapViewState,
  getViewState: () => MapViewState,
  onFilterChange: (scope: MapFilterChangeScope) => void,
  onViewChange: (nextState: MapViewState) => void
): HTMLElement[] {
  if (parseMapOrientation(map.info.orientation) === null) {
    return [errorState(unsupportedOrientationMessage(map))];
  }

  return [
    renderMapSurface(map, points, filters, viewState, getViewState, onFilterChange, onViewChange),
    renderMapSummary(map, points)
  ];
}

function readLayerPoints(map: MapState): LayerPoint[] {
  const players = Array.isArray(map.live?.players) ? map.live.players : [];
  const mobs = Array.isArray(map.live?.mobs) ? map.live.mobs : [];
  const pointsOfInterest = normalizeMapPointDisplayNames([
    ...(Array.isArray(map.live?.pointsOfInterest) ? map.live.pointsOfInterest : []),
    ...(Array.isArray(map.live?.nodes) ? map.live.nodes : [])
  ]);
  return [
    ...players.map((player) => ({
      name: player.name,
      kind: 'player' as const,
      key: entityKey('player', player.name),
      iconUrl: null,
      alive: player.alive,
      x: player.x,
      y: player.y,
      z: player.z
    })),
    ...mobs.map((point) => mapPointToLayer(point, 'mob')).filter(isLayerPoint),
    ...pointsOfInterest.map((point) => mapPointToLayer(point, 'poi')).filter(isLayerPoint)
  ].filter((point) => isFocusedLayerKind(point.kind) && hasRenderableMapMarker(point) && isUsablePoint(point, map));
}

function storedPointKey(point: LayerPoint): string {
  if (point.kind === 'player') {
    return `player:${normalizeEntityText(point.name)}`;
  }

  return [
    point.kind,
    normalizeEntityText(point.name),
    Math.round(point.x / 250),
    Math.round(point.y / 250),
    Math.round(point.z / 250)
  ].join(':');
}

function isMovingKind(kind: LayerKind): boolean {
  return kind === 'ship' || kind === 'mob';
}

function mergeStoredLayerPoints(previous: StoredLayerPoint[], incoming: LayerPoint[], now: number): StoredLayerPoint[] {
  const players = incoming
    .filter((point) => point.kind === 'player')
    .map((point) => ({
      ...point,
      storeKey: storedPointKey(point),
      lastSeenAt: now,
      missingSinceAt: null
    }));
  const incomingActors = incoming.filter((point) => point.kind !== 'player');
  const previousActors = previous.filter((point) => point.kind !== 'player');
  const nextActors = new Map<string, StoredLayerPoint>();

  for (const point of incomingActors) {
    const storeKey = storedPointKey(point);
    nextActors.set(storeKey, {
      ...point,
      storeKey,
      lastSeenAt: now,
      missingSinceAt: null
    });
  }

  const incomingMovers = new Set(incomingActors
    .filter((point) => isMovingKind(point.kind))
    .map((point) => `${point.kind}:${point.key}`));

  const likelyPartialActorSnapshot = previousActors.length >= ACTOR_PARTIAL_BASELINE &&
    incomingActors.length < previousActors.length * ACTOR_PARTIAL_RATIO;

  for (const previousPoint of previousActors) {
    if (nextActors.has(previousPoint.storeKey)) {
      continue;
    }

    // It moved, so its last position is not kept: that would show it twice, once where it no longer is.
    if (!likelyPartialActorSnapshot && incomingMovers.has(`${previousPoint.kind}:${previousPoint.key}`)) {
      continue;
    }

    const missingSinceAt = previousPoint.missingSinceAt ?? now;
    if (likelyPartialActorSnapshot || now - missingSinceAt <= ACTOR_RETENTION_MS) {
      nextActors.set(previousPoint.storeKey, {
        ...previousPoint,
        missingSinceAt
      });
    }
  }

  return [
    ...players,
    ...Array.from(nextActors.values())
  ];
}

export async function renderMapView(_context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Map view');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const dataSlot = el('div');
  const filters: MapFilterState = {
    layers: {
      player: true,
      mob: true,
      ship: true,
      'fast-travel': true,
      building: true,
      resource: true,
      location: true,
      pickup: true,
      poi: true
    },
    entities: {},
    expanded: {
      player: false,
      mob: true,
      ship: true,
      'fast-travel': true,
      building: true,
      resource: true,
      location: true,
      pickup: true,
      poi: true
    },
    search: '',
    panelOpen: true
  };
  let viewState: MapViewState = { zoom: 1, panX: 0, panY: 0 };
  let currentMap: MapState | null = null;
  let storedPoints: StoredLayerPoint[] = [];
  let timer: number | null = null;
  let renderedStructureSignature: string | null = null;

  function renderCurrentMap(): void {
    if (!currentMap) {
      return;
    }

    const activeElement = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const restoreFilterSearch = activeElement?.matches('input[aria-label="Filter map entities"]') === true;
    const searchSelectionStart = restoreFilterSearch && activeElement instanceof HTMLInputElement
      ? activeElement.selectionStart
      : null;
    const searchSelectionEnd = restoreFilterSearch && activeElement instanceof HTMLInputElement
      ? activeElement.selectionEnd
      : null;
    renderedStructureSignature = mapStructureSignature(currentMap);
    dataSlot.replaceChildren(
      ...renderMapData(
        currentMap,
        storedPoints,
        filters,
        viewState,
        () => viewState,
        (scope) => {
          if (scope === 'markers') {
            updateDynamicMapContent();
            return;
          }

          renderCurrentMap();
        },
        (nextState) => {
          viewState = nextState;
          updateMapViewport();
        }
      )
    );
    if (restoreFilterSearch) {
      const nextSearch = dataSlot.querySelector<HTMLInputElement>('input[aria-label="Filter map entities"]');
      nextSearch?.focus();
      if (nextSearch && searchSelectionStart !== null && searchSelectionEnd !== null) {
        nextSearch.setSelectionRange(
          Math.min(searchSelectionStart, nextSearch.value.length),
          Math.min(searchSelectionEnd, nextSearch.value.length)
        );
      }
    }
  }

  function updateMapViewport(): void {
    if (!currentMap) {
      return;
    }

    if (parseMapOrientation(currentMap.info.orientation) === null) {
      return;
    }

    const surface = dataSlot.querySelector<HTMLElement>('.map-surface');
    const summary = dataSlot.querySelector<HTMLElement>('.map-summary');
    if (!surface || !summary) {
      renderCurrentMap();
      return;
    }

    syncMapViewport(surface, currentMap, viewState, storedPoints, filters);
    summary.replaceWith(renderMapSummary(currentMap, storedPoints));
  }

  function updateDynamicMapContent(): void {
    updateMapViewport();
  }

  async function refreshMap(): Promise<void> {
    try {
      const map = await getMap();
      const incomingPoints = readLayerPoints(map);
      currentMap = map;
      storedPoints = mergeStoredLayerPoints(storedPoints, incomingPoints, Date.now());
      const nextSignature = mapStructureSignature(map);
      if (nextSignature !== renderedStructureSignature) {
        renderCurrentMap();
      } else {
        updateDynamicMapContent();
      }
      const sourceTime = typeof map.live?.timestamp === 'number'
        ? new Date(map.live.timestamp * 1000).toLocaleTimeString()
        : new Date().toLocaleTimeString();
      output.textContent = `Live coordinates refreshed ${sourceTime}.`;
    } catch (error) {
      if (!currentMap) {
        dataSlot.replaceChildren(errorState(error instanceof Error ? error.message : 'Map unavailable'));
      }
      output.textContent = error instanceof Error ? error.message : 'Map refresh failed';
    }
  }

  function stopTimer(): void {
    if (timer !== null) {
      globalThis.clearInterval(timer);
      timer = null;
    }
  }

  function startTimer(): void {
    if (timer !== null) {
      return;
    }

    if (!root.isConnected) {
      return;
    }

    timer = window.setInterval(() => {
      if (!root.isConnected) {
        stopTimer();
        return;
      }

      void refreshMap();
    }, MAP_REFRESH_MS);
  }

  root.addEventListener('wrsm:view-pause', stopTimer);
  root.addEventListener('wrsm:view-activate', startTimer);
  root.addEventListener('wrsm:view-resume', () => {
    startTimer();
    void refreshMap();
  });

  append(dataSlot, emptyState('Loading map data...'));
  append(root, dataSlot, output);
  void refreshMap().finally(startTimer);

  return root;
}
