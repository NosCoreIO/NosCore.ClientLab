// Drives the running client through its own functions instead of the mouse, for automated tests and agents.
// The page writes one JSON request at a time into a shared buffer; the game thread serves it between window messages
// (hle_control.c), reading the client's objects straight from guest memory and calling the client's functions with
// Delphi's register convention. Nothing here builds or sends a packet: every action is a call the client's own UI
// makes, so the client sends whatever it would have sent for that click.
//
// Buffer: Int32 [0] = request sequence, [1] = answered sequence, [2] = request length, [3] = answer length, then the
// UTF-8 JSON bytes from offset 16.
'use strict';

const CONTROL_BYTES = 8 << 20;
self.controlBuf = new SharedArrayBuffer(CONTROL_BYTES);

(() => {
  const head = new Int32Array(self.controlBuf, 0, 4);
  const body = new Uint8Array(self.controlBuf, 16);
  const encoder = new TextEncoder(), utf8 = new TextDecoder();
  const ansi = new TextDecoder(`windows-${self.ansiCodePage || 1252}`);

  // ---- guest memory (identity-mapped into the wasm heap) ----
  let view = null;
  const dv = () => (view && view.buffer === HEAPU8.buffer ? view : (view = new DataView(HEAPU8.buffer)));
  const inRange = (a, n = 4) => a >= 0x10000 && a + n <= HEAPU8.length;
  const u8 = (a) => (inRange(a, 1) ? HEAPU8[a] : 0);
  const s8 = (a) => (u8(a) << 24) >> 24;
  const u16 = (a) => (inRange(a, 2) ? dv().getUint16(a, true) : 0);
  const s16 = (a) => (u16(a) << 16) >> 16;
  const i32 = (a) => (inRange(a) ? dv().getInt32(a, true) : 0);
  const u32 = (a) => (inRange(a) ? dv().getUint32(a, true) : 0);
  const ptr = (a) => (a ? u32(a) : 0);
  const str = (p, max = 64) => {
    if (!inRange(p, 1)) return '';
    let end = p;
    while (end < p + max && end < HEAPU8.length && HEAPU8[end]) end++;
    return ansi.decode(HEAPU8.slice(p, end));
  };
  // Delphi TList: VMT, +4 item array, +8 count.
  const listCount = (l) => (l && u32(l) ? Math.max(0, Math.min(i32(l + 8), 4096)) : 0);
  const listItem = (l, i) => ptr(ptr(l + 4) + i * 4);

  // ---- locating the client's globals and functions by their code ----
  const code = () => {
    const pe = 0x400000 + u32(0x400000 + 0x3c);
    const sections = u16(pe + 6), first = pe + 24 + u16(pe + 20);
    for (let k = 0; k < sections; k++) {
      const s = first + 40 * k;
      if (u32(s + 36) & 0x20000000) return { start: 0x400000 + u32(s + 12), size: u32(s + 8) };
    }
    return { start: 0x401000, size: 0 };
  };
  const parse = (sig) => sig.split(' ').map((b) => (b === '??' ? -1 : parseInt(b, 16)));
  function scanAll(sig) {
    const found = [];
    for (let from = 0, a; (a = scan(sig, from)); from = a + 1) found.push(a);
    return found;
  }
  function scan(sig, from = 0) {
    const p = parse(sig), { start, size } = code(), end = start + size - p.length;
    const bytes = HEAPU8;
    for (let a = bytes.indexOf(p[0], Math.max(start, from)); a >= 0 && a <= end; a = bytes.indexOf(p[0], a + 1)) {
      let k = 1;
      while (k < p.length && (p[k] < 0 || bytes[a + k] === p[k])) k++;
      if (k === p.length) return a;
    }
    return 0;
  }
  // A global behind `mov eax, [slot]`: the slot holds the address of the Delphi variable that holds the object.
  const global = (sig) => { const site = scan(sig); return site ? ptr(u32(site + 1)) : 0; };
  const callTarget = (sig) => { const site = scan(sig); return site ? (site + 5 + i32(site + 1)) >>> 0 : 0; };

  const SIG = {
    scene: 'A1 ?? ?? ?? ?? 8B 00 8B 70 ?? 8D 86',
    player: 'A1 ?? ?? ?? ?? 8B 00 3B 78 ?? 0F 84',
    inventory: 'A1 ?? ?? ?? ?? 8B 00 8B 80 ?? ?? ?? ?? E8 ?? ?? ?? ?? 83 7D ?? ?? 75',
    // The client's lookup of a pocket's item list: (list to fill in, window 0 for the bag, pocket), true when there is one.
    pocketList: '53 33 DB 83 FA 06 0F 87 ?? ?? ?? ?? FF 24 95 ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? ?? 83 F9 0A',
    mates: 'A1 ?? ?? ?? ?? 8B 00 8B 10 FF 52 ?? 6A ?? A1',
    buffs: 'A1 ?? ?? ?? ?? 8B 00 8B 80 ?? ?? ?? ?? 8B 10 FF 52 ?? E8',
    skills: 'A1 ?? ?? ?? ?? 8B 00 8B 80 ?? ?? ?? ?? 8B D3 E8 ?? ?? ?? ?? 8B D8',
    skillUi: 'A1 ?? ?? ?? ?? 8B 00 66 8B 4F',
    mateManager: 'A1 ?? ?? ?? ?? 8B 00 8A 14',
    targetUi: 'A1 ?? ?? ?? ?? 8B 00 80 78 ?? ?? 74 ?? A1 ?? ?? ?? ?? 8B 00 E8 ?? ?? ?? ?? 8B 15 ?? ?? ?? ?? 83 3A ?? 76 ?? ' +
      '8B 15 ?? ?? ?? ?? 8B 12 FF 02 80 3D ?? ?? ?? ?? ?? 0F 85 ?? ?? ?? ?? 6A ?? 6A ?? 6A ?? 8B 15 ?? ?? ?? ?? 8B 12 33 C9',
    preWalk: '80 78 ?? ?? 74 ?? 8B 15 ?? ?? ?? ?? 8B 12',
    walk: '55 8B EC 83 C4 ?? 53 56 57 66 89 4D ?? 89 55 ?? 8B F8 33 DB',
    interact: '66 83 B8 ?? ?? ?? ?? ?? 7D ?? 6A',
    armSkill: '53 56 57 55 51 88 0C ?? 8B F2 8B F8',
    pickup: '53 56 57 55 8B F2 8B F8 33 DB 8B C7',
    collect: '53 56 57 55 8B F2 8B E8 33 DB A1',
    rest: '55 8B EC B9 ?? ?? ?? ?? 6A ?? 6A ?? 49 75 ?? 51 53 56 57 33 C0',
    select: '55 8B EC 83 C4 ?? 53 56 88 4D ?? 89 55 ?? 89 45 ?? EB ?? EB ?? 39 19 83 7D',
    // Every yes/no box (qna, dlg and their i18n forms) comes from one pool; this takes the next box and stores its answer callback.
    dialogs: '55 8B EC 53 A1 ?? ?? ?? ?? 8B 00 E8 ?? ?? ?? ?? 8B D8 8B 83 ?? ?? ?? ?? 05 ?? ?? ?? ?? E8 ?? ?? ?? ?? 8B 45 08 89 83',
    // A yes/no box button: hide the box, then call its callback with the button's tag (1 yes, 0 no).
    // What a double click on an inventory slot calls: (game, slot record) where the record is item, kind, pocket, slot.
    useItem: '53 56 8B DA 8B F0 83 3B 00 0F 84 ?? ?? ?? ?? E8 ?? ?? ?? ?? 31 03',
    // Its callers load the game object behind `mov eax, [slot]` right after `lea edx, [esi+0xb0]`.
    game: '8D 96 B0 00 00 00 A1 ?? ?? ?? ?? 8B 00 E8',
    // Where u_i reads its user from: the type byte at +0x28 of the object behind this slot, then its id at +0x24.
    itemUser: '6A 64 68 ?? ?? ?? ?? A1 ?? ?? ?? ?? 8B 00 8A 40 28 E8',
    // The npc_req handler closing the NPC talk window (visible at +0x18, closed by its virtual +0x50) before a dialog.
    npcDialog: '83 7D FC FF 75 ?? A1 ?? ?? ?? ?? 8B 00 33 D2 E8',
    // The gp handler growing the map's portal array (28-byte records) by one before filling it.
    portals: 'A1 ?? ?? ?? ?? 8B 00 E8 ?? ?? ?? ?? 8B D8 8D 43 01 50 A1 ?? ?? ?? ?? B9 01 00 00 00 8B 15 ?? ?? ?? ?? E8 ?? ?? ?? ?? 83 C4 04 8D 4D D4',
    // The client's string allocator, used for a small scratch record the client's own code can read.
    newString: '85 C0 7E ?? 50 83 C0 0A 83 E0 FE 50 E8',
    // A mate's order to attack an entity, as a click on a monster with the mates in control gives it: (mate AI, entity).
    mateAttack: '53 56 8B F2 8B D8 8B C3 E8 ?? ?? ?? ?? 84 C0 74 ?? 83 BB ?? ?? ?? ?? 00 77 ?? 85 F6',
    // A mate's order to walk to a cell, which sends ptctl: (mate AI, cell as x | y << 16, mode, 1, 1).
    mateMove: '55 8B EC 83 C4 E4 53 56 57 8B F9 89 55 FC 8B D8 C6 45 FB 00',
    // A floor click's order to the mates in control: (mate manager, cell as x | y << 16). Its list of those mates is
    // at +0x2c of the record at +0x40.
    mateClickMove: '53 56 57 83 C4 D8 89 54 24 04 89 04 24 8B 04 24 8B 40 40 8B 40 2C 83 78 08 00',
    // A click on one of the player's own mates: (record at mate manager +0x40, mate entity). It puts that mate in control.
    mateSelect: '53 56 8B DA 8B F0 85 DB 74 ?? 6A 00 8B C3 E8 ?? ?? ?? ?? 84 C0 74 ?? 53 33 C9 B2 01 8B C6 E8',
    // Drops a mate's current target before a new order.
    mateStop: 'C6 40 13 00 C7 40 14 FF FF FF FF 33 D2 88 50 11',
    // A click on a line of the NPC talk window: (window, line); sends the line's command with the NPC, then closes it.
    talkOption: '55 8B EC B9 0B 00 00 00 6A 00 6A 00 49 75 F9 51 53 56 57 89 55 FC 8B F0 33 C0 55 68 ?? ?? ?? ?? 64 FF 30 64 89 20 E8 ?? ?? ?? ?? 8B 96 44 01 00 00',
    // Some talk lines (Get Quest) open an offer window holding the line's command; its button handler sends that command
    // for the button tagged 0 and goes back to the talk for 1. The slot is where the offer stores the command.
    offerWindow: 'A1 ?? ?? ?? ?? 8B 00 05 1C 01 00 00 8B 55 FC E8',
    offerButton: '53 8B D8 8B 42 60 83 E8 01 72 04 74 16 EB 20',
    // The score handler opening the reward window (time-space score, raid box) behind this slot.
    rewardWindow: '8B 80 A4 00 00 00 8B 48 28 A1 ?? ?? ?? ?? 8B 00 E8',
    // The reward window's Draw Item button handler: (window, button); it sends rsel once per window.
    drawItem: '80 B8 A0 01 00 00 00 75 ?? C6 80 A0 01 00 00 01 8A 52 60',
    dialogButton: '53 56 8B F2 8B D8 8A 15 ?? ?? ?? ?? 8B C3 8B 08 FF 51 ?? 66 83 BB ?? ?? ?? ?? 00 74 ?? 8B 46 ?? 50 8B 4B ?? 8B D3 8B 83 ?? ?? ?? ?? FF 93',
    // The talk window's paging buttons: (window, button); tag 2 is a left click on the text (next page), tag 3 runs it to
    // the last page, as Escape does.
    talkPage: '53 56 51 8B DA 8B F0 E8 ?? ?? ?? ?? 8B 96 44 01 00 00 03 96 48 01 00 00 3B C2 0F 82 ?? ?? ?? ?? 8B 43 60 83 F8 04',
    // The rbr handler filling the time-space window behind this slot.
    timeSpaceWindow: 'A1 ?? ?? ?? ?? 8B 00 C6 80 44 01 00 00 01 66 8B 53 0E 66 8B 43 0C E8',
    // The time-space window's buttons: (window, button); tag 0 (START) and 1 (record attempt) send treq.
    timeSpaceButton: '53 56 8B D8 8B F2 8B 46 60 83 E8 02 72 07 83 E8 03 74',
    // The quest panel, a field of the window behind this slot: `mov eax, [eax + panel]`.
    questWindow: 'A1 ?? ?? ?? ?? 8B 00 8B 80 ?? ?? ?? ?? E8 ?? ?? ?? ?? 80 3D ?? ?? ?? ?? 00 75 12 80 3D',
    // A click on a quest of the panel: (panel, index).
    questSelect: '53 56 57 55 8B F2 8B D8 8B C3 E8 ?? ?? ?? ?? 83 FE FF 0F 8E ?? ?? ?? ?? 33 C0 8A 83 B0 00 00 00 3B F0',
    // The panel's quest button: for a quest the client counts as done it asks to collect the reward (Yes sends qt 4
    // <slot>), otherwise to give the quest up (Yes sends qt 3 <slot>); slot 5 only ever offers the reward.
    questButton: '53 56 8B D8 8B 83 F8 04 00 00 83 F8 FF 0F 8E ?? ?? ?? ?? 80 BB B0 00 00 00 00 0F 86',
    // The rc_blist handler reaching the NosBazaar window behind this slot.
    bazaarWindow: 'A1 ?? ?? ?? ?? 8B 00 E8 ?? ?? ?? ?? 8D 4D E8 33 D2 8B 45 FC 8B 18 FF 53 0C',
    // The NosBazaar Search button handler: (window, button). It reads the Name field (`mov eax, [ebx + name]` at +0x49),
    // refuses a one-letter name with a message, and asks for the first page.
    bazaarSearch: '55 8B EC 33 C9 51 51 51 51 53 8B D8 33 C0 55 68 ?? ?? ?? ?? 64 FF 30 64 89 20 80 BB ?? ?? 00 00 00 ' +
      '0F 85 ?? ?? ?? ?? 80 BB ?? ?? 00 00 00 0F 85 ?? ?? ?? ?? 33 D2 8B C3 E8 ?? ?? ?? ?? 33 D2 8B C3 E8 ?? ?? ?? ?? 8D 55 F8 8B 83',
    // The NosBazaar previous-page arrow: it checks the page (+5) and the two waiting flags (+14, +23), lowers the page and
    // calls the window's search with edx 0, which asks for the page the field holds.
    bazaarPage: '53 8B D8 83 BB ?? ?? 00 00 00 7E ?? 80 BB ?? ?? 00 00 00 75 ?? 80 BB ?? ?? 00 00 00 75 ?? FF 8B ?? ?? 00 00 33 D2 8B C3 E8',
    // The NosBazaar List button handler: (window, button). It reads the item slot (`mov eax, [ebx + slot]` at +0x3d),
    // refuses an empty or zero price read from the price field (`mov eax, [ebx + price]` at +0x8a), then sends c_reg.
    bazaarRegister: '55 8B EC B9 0B 00 00 00 6A 00 6A 00 49 75 F9 51 53 56 8B D8 33 C0 55 68 ?? ?? ?? ?? 64 FF 30 64 89 20 ' +
      '33 D2 8B C3 E8 ?? ?? ?? ?? 83 BB ?? ?? 00 00 02 75 07 BE 01 00 00 00 EB 02 33 F6 8B 83',
    // The register slot's drop handler keeping the dragged inventory slot in the sale amount box it opens.
    saleAmountBox: 'A1 ?? ?? ?? ?? 8B 00 89 B8 EC 00 00 00 8B 83 CC 00 00 00',
    // A tab strip's tab handler: (window, tab) with the tab index in the tab's tag; the NosBazaar uses it for Buy, List
    // and Administration, and so does another window, so every match is kept.
    tabStrip: '53 56 57 8B F2 8B D8 8B C6 E8 ?? ?? ?? ?? 33 C0 8A 83 ?? ?? 00 00 8B FE 3B 47 60 75 10',
    // The inventory's pocket tab handler: (inventory, tab) with the pocket in the tab's tag.
    inventoryTab: '53 56 57 55 8B F2 8B D8 33 C0 8A 83 ?? ?? 00 00 8B FE 3B 47 60 75 13 8B 84 83',
    // A message shown in an info box: the box comes from the info box pool behind this slot, its text goes to +23.
    infoBoxes: 'A1 ?? ?? ?? ?? 8B 00 E8 ?? ?? ?? ?? 8B D8 C6 83 F0 00 00 00 00 8D 83 ?? ?? 00 00',
    // An edit field's text setter: (edit, WideString); it stores the text with `lea eax, [ebx + text]` at +30.
    setEditText: '53 56 8B F2 8B D8 33 C0 89 83 80 00 00 00 33 C0 89 83 8C 00 00 00 8D 43 74 E8',
    // The n_inv handler filling the NPC shop window behind this slot.
    shopWindow: 'A1 ?? ?? ?? ?? 8B 00 E8 ?? ?? ?? ?? A1 ?? ?? ?? ?? 8B 00 E8 ?? ?? ?? ?? D8 1D',
    // The n_inv handler clearing the skill shop window's list behind this slot before refilling it.
    skillShopWindow: 'A1 ?? ?? ?? ?? 8B 00 8B 80 2C 01 00 00 8B 10 FF 52 08',
    // The n_inv handler adding a plus skill to the Skill Academy window (its class skills tab) behind this slot.
    skillAcademyWindow: 'A1 ?? ?? ?? ?? 8B 00 8B 80 20 01 00 00 8B D3',
    // A shop slot's buy action reusing the amount box behind this slot: it stores the slot in the box (+0xe0).
    amountBox: 'A1 ?? ?? ?? ?? 8B 00 8B D7 E8 ?? ?? ?? ?? A1 ?? ?? ?? ?? 8B 00 89 B8 E0 00 00 00',
    // The parcel handler adding a received parcel to the Postbox behind this slot: (window, packet).
    postbox: 'A1 ?? ?? ?? ?? 8B 00 8B D3 E8 ?? ?? ?? ?? A1 ?? ?? ?? ?? 8B 00 E8 ?? ?? ?? ?? 85 C0 7E',
    // A received parcel row's Receive button: (row, button); it sends pcl 4 then pcl 2 with the parcel id.
    parcelReceive: '55 8B EC 33 C9 51 51 51 51 53 8B D8 33 C0 55 68 ?? ?? ?? ?? 64 FF 30 64 89 20 33 D2 8B C3 E8 ?? ?? ?? ?? 8D 55 F8 8B 83 E8 00 00 00 0F BF 00',
    // The row's delete button: (row, button); it opens a Delete? box whose yes answer is pcl 5 with the parcel id.
    parcelDelete: '55 8B EC 6A 00 6A 00 53 56 8B F0 33 C0 55 68 ?? ?? ?? ?? 64 FF 30 64 89 20 A1 ?? ?? ?? ?? 8B 00 50 68 ?? ?? ?? ?? E8 ?? ?? ?? ?? 8B D8 8B 83 B0 00 00 00 05 B4 00 00 00',
  };
  let api = null;
  function resolve() {
    if (api) return api;
    api = {
      scene: global(SIG.scene), player: global(SIG.player), inventory: global(SIG.inventory), mates: global(SIG.mates),
      pocketList: scan(SIG.pocketList),
      buffs: global(SIG.buffs), skills: global(SIG.skills), skillUi: global(SIG.skillUi),
      mateManager: global(SIG.mateManager), targetUi: global(SIG.targetUi),
      preWalk: scan(SIG.preWalk), walk: scan(SIG.walk), interact: scan(SIG.interact), armSkill: scan(SIG.armSkill),
      pickup: scan(SIG.pickup), collect: scan(SIG.collect), rest: scan(SIG.rest), select: scan(SIG.select),
      dialogs: (() => { const site = scan(SIG.dialogs); return site ? ptr(u32(site + 5)) : 0; })(),
      dialogButton: scan(SIG.dialogButton),
      useItem: scan(SIG.useItem),
      rewardWindow: (() => { const site = scan(SIG.rewardWindow); return site ? ptr(u32(site + 10)) : 0; })(),
      drawItem: scan(SIG.drawItem), talkOption: scan(SIG.talkOption),
      offerWindow: global(SIG.offerWindow), offerButton: scan(SIG.offerButton),
      mateAttack: scan(SIG.mateAttack), mateMove: scan(SIG.mateMove), mateStop: scan(SIG.mateStop),
      mateClickMove: scan(SIG.mateClickMove), mateSelect: scan(SIG.mateSelect),
      game: (() => { const site = scan(SIG.game); return site ? ptr(u32(site + 7)) : 0; })(),
      newString: scan(SIG.newString),
      portals: global(SIG.portals),
      npcDialog: (() => { const site = scan(SIG.npcDialog); return site ? ptr(u32(site + 7)) : 0; })(),
      itemUser: (() => { const site = scan(SIG.itemUser); return site ? ptr(u32(site + 8)) : 0; })(),
      talkPage: scan(SIG.talkPage),
      timeSpaceWindow: global(SIG.timeSpaceWindow), timeSpaceButton: scan(SIG.timeSpaceButton),
      questWindow: global(SIG.questWindow),
      questPanel: (() => { const site = scan(SIG.questWindow); return site ? u32(site + 9) : 0; })(),
      questSelect: scan(SIG.questSelect), questButton: scan(SIG.questButton),
      bazaarWindow: global(SIG.bazaarWindow), bazaarSearch: scan(SIG.bazaarSearch), bazaarPage: scan(SIG.bazaarPage),
      setEditText: scan(SIG.setEditText),
      bazaarRegister: scan(SIG.bazaarRegister), saleAmountBox: global(SIG.saleAmountBox), tabStrip: scanAll(SIG.tabStrip),
      inventoryTab: scan(SIG.inventoryTab),
      infoBoxes: global(SIG.infoBoxes), infoText: (() => { const site = scan(SIG.infoBoxes); return site ? u32(site + 23) : 0; })(),
      shopWindow: global(SIG.shopWindow), skillShopWindow: global(SIG.skillShopWindow),
      skillAcademyWindow: global(SIG.skillAcademyWindow), amountBox: global(SIG.amountBox),
      postbox: global(SIG.postbox), parcelReceive: scan(SIG.parcelReceive), parcelDelete: scan(SIG.parcelDelete),
    };
    return api;
  }
  const obj = (name) => ptr(resolve()[name]);

  // ---- object layouts ----
  const SCENE = { players: 0x0c, monsters: 0x10, npcs: 0x14, items: 0x18, grid: 0x20, groundX: 0x54, groundY: 0x56 };
  const ENT = { kind: 0x04, id: 0x08, x: 0x0c, y: 0x0e, hp: 0xc8, mp: 0xc9, collect: 0x158, mateKind: 0x160,
    untargetable: 0x194, map: 0x1a4, morph: 0x1b9, vnum: 0x1c2, def: 0x1c4, displayName: 0x1dc, playerName: 0x1f8,
    level: 0x150, heroLevel: 0x151 };
  const DEF = { name: 0x04, race: 0x0c, flags: 0x2f, boss: 0x3a0 };
  const MGR = { action: 0x14, entity: 0x20, id: 0x24, kind: 0x28, sitting: 0xa9 };
  const OBJECT_RACE = 8, UNTARGETABLE = 0x10;
  const TARGET_UI = { entity: 0x34, selected: 0x38 };
  const SKILL = { def: 0x08, cooldown: 0x24, name: 0x14, castId: 0x18, self: 0x1c, range: 0x30, target: 0x38, area: 0x40,
    combo: 0x68, mp: 0x102, list: 0x160 };

  const KINDS = { 1: 'player', 2: 'monster', 3: 'npc' };
  function entityInfo(e, kind = KINDS[u8(e + ENT.kind)] || 'object') {
    const def = ptr(e + ENT.def), race = def ? i32(def + DEF.race) : 0;
    let name = kind === 'player' ? str(ptr(e + ENT.playerName)) : str(ptr(def + DEF.name));
    if (!name) name = str(ptr(e + ENT.displayName));
    return {
      id: i32(e + ENT.id), kind, vnum: s16(e + ENT.vnum), x: u16(e + ENT.x), y: u16(e + ENT.y), hp: s8(e + ENT.hp),
      mp: s8(e + ENT.mp), name, boss: !!(def && u8(def + DEF.boss)),
      targetable: !(race === OBJECT_RACE || (def && u8(def + DEF.flags) === UNTARGETABLE) || u8(e + ENT.untargetable) === 1),
      collectable: kind === 'npc' && race === OBJECT_RACE && u8(e + ENT.kind) === 3 && u8(e + ENT.collect) === 1,
    };
  }

  function entities(list, kind, selfId, keep = () => true) {
    const out = [];
    for (let i = 0, n = listCount(list); i < n; i++) {
      const e = listItem(list, i), id = i32(e + ENT.id);
      if (!e || id <= 0 || (kind === 'player' && id === selfId)) continue;
      const info = entityInfo(e, kind);
      if (keep(info)) out.push(info);
    }
    return out;
  }

  function groundItems(list, keep = () => true) {
    const out = [];
    for (let i = 0, n = listCount(list); i < n; i++) {
      const it = listItem(list, i), id = i32(it + ENT.id);
      if (!it || id <= 0) continue;
      const info = { id, vnum: s16(it + 0xca), x: u16(it + ENT.x), y: u16(it + ENT.y), owner: i32(it + 0xd8),
        name: str(ptr(ptr(it + 0xcc) + 0x38)) };
      if (keep(info)) out.push(info);
    }
    return out;
  }

  // The bag's pockets as the client numbers them: equipment, main, etc., miniland, specialist, costume, mount and raid.
  const POCKETS = [0, 1, 2, 3, 6, 7, 9, 10];
  // One list per pocket, indexed by slot, empty slots nil.
  const pocketLists = () => {
    const lookup = need(resolve().pocketList, 'inventory pockets not found in this build');
    return POCKETS.map((pocket) => { const out = scratchRecord(); return call(lookup, out, 0, pocket) & 0xff ? ptr(out) : 0; });
  };
  function inventoryItems() {
    const inv = obj('inventory'), out = [];
    if (!inv) return out;
    for (const list of pocketLists()) {
      for (let i = 0, n = listCount(list); i < n; i++) {
        const item = ptr(listItem(list, i)), def = item && ptr(item + 0x08);
        if (item && def) out.push({ item, def });
      }
    }
    return out;
  }
  function inventory() {
    return inventoryItems().map(({ item, def }) => ({ vnum: i32(def + 0x30), pocket: s8(item + 0x1c), slot: s16(item + 0x1e),
      amount: s16(item + 0x20), name: str(ptr(def + 0x38)) }));
  }

  function skills() {
    const list = ptr(obj('skills') + SKILL.list), out = [];
    for (let i = 0, n = listCount(list); i < n; i++) {
      const inst = ptr(listItem(list, i)), def = ptr(inst + SKILL.def);
      if (!inst || !def) continue;
      const range = u8(def + SKILL.range);
      out.push({ castId: u16(def + SKILL.castId), vnum: i32(def), name: str(ptr(def + SKILL.name)),
        ready: i32(inst + SKILL.cooldown) === 0, range, area: u8(def + SKILL.area), self: u8(def + SKILL.self) === 2,
        ground: u8(def + SKILL.target) === 3, mp: u16(def + SKILL.mp) });
    }
    return out;
  }

  // Cells between two points as the client counts them for skill range: the larger of the two axis distances.
  const cells = (a, b) => Math.max(Math.abs(a.x - b.x), Math.abs(a.y - b.y));

  // radius limits the lists to that many cells around the character, vnums to those monster/NPC/item vnums, and
  // kinds to some of monsters, npcs, players and items.
  function state({ radius, vnums, kinds } = {}) {
    const mgr = obj('player'), self_ = ptr(mgr + MGR.entity), id = i32(mgr + MGR.id);
    if (!mgr || !self_ || id <= 0) return { inWorld: false };
    const ui = obj('targetUi'), target = u8(ui + TARGET_UI.selected) ? ptr(ui + TARGET_UI.entity) : 0;
    const scene = obj('scene');
    const selected = inRange(target) ? entityInfo(target) : null;
    const me = { x: u16(self_ + ENT.x), y: u16(self_ + ENT.y) };
    const keep = (e) => {
      e.distance = cells(me, e);
      return (radius === undefined || radius === null || e.distance <= radius) && (!vnums?.length || vnums.includes(e.vnum));
    };
    const want = (k) => (!kinds?.length || kinds.includes(k));
    const nearest = (l) => l.sort((a, b) => a.distance - b.distance);
    const list = (k, kind) => (want(k) ? nearest(entities(ptr(scene + SCENE[k]), kind, id, keep)) : undefined);
    return {
      inWorld: true,
      character: { id, name: str(ptr(self_ + ENT.playerName)), map: i32(self_ + ENT.map), x: u16(self_ + ENT.x),
        y: u16(self_ + ENT.y), level: u8(self_ + ENT.level), heroLevel: u8(self_ + ENT.heroLevel), hp: s8(self_ + ENT.hp),
        mp: s8(self_ + ENT.mp), sitting: !!u8(mgr + MGR.sitting), morph: u8(self_ + ENT.morph), action: i32(mgr + MGR.action) },
      target: selected,
      monsters: list('monsters', 'monster'),
      npcs: list('npcs', 'npc'),
      players: list('players', 'player'),
      items: want('items') ? nearest(groundItems(ptr(scene + SCENE.items), keep)) : undefined,
    };
  }

  // The portals of the current map as the client keeps them from its gp packets.
  const PORTAL = { size: 28, x: 0x00, y: 0x02, map: 0x10, type: 0x14, id: 0x18 };
  function portals() {
    const arr = obj('portals'), out = [];
    if (!arr) return out;
    const n = Math.min(i32(arr - 4), 1024);
    for (let i = 0; i < n; i++) {
      const p = arr + i * PORTAL.size;
      out.push({ id: s16(p + PORTAL.id), x: s16(p + PORTAL.x), y: s16(p + PORTAL.y), map: i32(p + PORTAL.map), type: s16(p + PORTAL.type) });
    }
    return out;
  }

  function grid() {
    const g = ptr(obj('scene') + SCENE.grid), w = u16(g), h = u16(g + 2);
    if (!g || !w || !h || w > 1024 || h > 1024) return null;
    // One character per row cell: '.' walkable, '#' blocked. Only the obstacle bit stops a player; the other bits
    // mark things such as line of sight.
    const rows = [];
    for (let y = 0; y < h; y++) {
      let row = '';
      for (let x = 0; x < w; x++) row += HEAPU8[g + 4 + x + y * w] & 1 ? '#' : '.';
      rows.push(row);
    }
    return { width: w, height: h, rows };
  }

  // ---- actions: the calls the client's own clicks and keys end in ----
  const call = (fn, a = 0, d = 0, c = 0, stack = []) => {
    if (!fn) throw new Error('client function not found in this build');
    if (stack.length > 3) throw new Error('at most three stack arguments are supported');
    return Module._control_call(fn, a, d, c, stack.length, stack[0] ?? 0, stack[1] ?? 0, stack[2] ?? 0) >>> 0;
  };
  const findIn = (list, id) => {
    for (let i = 0, n = listCount(list); i < n; i++) { const e = listItem(list, i); if (e && i32(e + ENT.id) === id) return e; }
    return 0;
  };
  const sceneList = (k) => ptr(obj('scene') + SCENE[k]);
  // Monsters, NPCs and players number their ids apart, so the same id can name one of each; kind picks the list.
  const ENTITY_LISTS = { monster: 'monsters', npc: 'npcs', player: 'players' };
  const entity = (id, kind) => (kind ? [ENTITY_LISTS[kind] ?? need(null, `kind is monster, npc or player, not ${kind}`)] : ['monsters', 'npcs', 'players'])
    .reduce((found, list) => found || findIn(sceneList(list), id), 0);
  const need = (v, what) => { if (!v) throw new Error(what); return v; };
  const player = () => need(obj('player'), 'not in the world');

  function skillDef(castId) {
    const list = ptr(obj('skills') + SKILL.list);
    for (let i = 0, n = listCount(list); i < n; i++) {
      const inst = ptr(listItem(list, i)), def = ptr(inst + SKILL.def);
      if (def && u16(def + SKILL.castId) === castId) return { def, ready: i32(inst + SKILL.cooldown) === 0 };
    }
    return null;
  }

  // ---- yes/no boxes ----
  // hasNo is set by dlg and left 0 by qnai, whose No only closes the box: the pool reuses boxes, so its no field still
  // holds the last dlg's command.
  const DIALOG = { visible: 0x18, hasNo: 0x60, code: 0xf0, text: 0xc8, yes: 0x104, no: 0x108 };
  const delphiString = (p) => (p ? str(p, Math.min(Math.max(i32(p - 4), 0), 1024)) : '');
  // A WideString: UTF-16, its byte length in front.
  const wideString = (p) => {
    const n = p ? Math.min(Math.max(i32(p - 4), 0), 2048) & ~1 : 0;
    return n && inRange(p, n) ? new TextDecoder('utf-16le').decode(HEAPU8.slice(p, p + n)) : '';
  };
  // The box's two buttons: neighbouring fields of one class whose tags are 1 (yes) and 0 (no).
  function dialogButtons(box) {
    const tag = u8(need(resolve().dialogButton, 'dialog button code not found in this build') + 31);
    for (let o = 0x20; o < 0x140; o += 4) {
      const a = ptr(box + o), b = ptr(box + o + 4);
      if (a && b && u32(a) && u32(a) === u32(b) && i32(a + tag) === 1 && i32(b + tag) === 0) return { yes: a, no: b };
    }
    return null;
  }
  function dialogs() {
    const pool = obj('dialogs'), out = [];
    if (!pool) return out;
    const boxes = ptr(pool + 0xc), n = u8(pool + 0x13) + 1;
    for (let i = 0; i < n && i < 64; i++) {
      const box = ptr(boxes + i * 4);
      if (!box || !u8(box + DIALOG.visible) || !u32(box + DIALOG.code)) continue;
      out.push({ index: i, text: delphiString(ptr(box + DIALOG.text)),
        yes: wideString(ptr(box + DIALOG.yes)), no: u32(box + DIALOG.hasNo) ? wideString(ptr(box + DIALOG.no)) : '' });
    }
    return out;
  }

  // Info boxes (a message and one Confirm button) come from a pool laid out like the yes/no one; Confirm is the box's
  // own button.
  function infoBoxes() {
    const pool = obj('infoBoxes'), text = resolve().infoText, out = [];
    if (!pool || !text) return out;
    const boxes = ptr(pool + 0xc), n = u8(pool + 0x13) + 1;
    for (let i = 0; i < n && i < 64; i++) {
      const box = ptr(boxes + i * 4);
      if (box && u8(box + DIALOG.visible)) out.push({ index: i, box, text: delphiString(ptr(box + text)) });
    }
    return out;
  }
  function confirmInfo({ index, text }) {
    const shown = infoBoxes();
    if (!shown.length) throw new Error('no info box is open');
    const b = need(text ? shown.find((x) => x.text.toLowerCase().includes(text.toLowerCase()))
      : index === undefined || index === null ? shown[0] : shown.find((x) => x.index === index),
    `no open info box ${text ? `contains "${text}"` : `has index ${index}`}; open: ${shown.map((x) => `${x.index} "${x.text}"`).join(', ')}`);
    const ok = need([...controls(b.box)].find((c) => u32(c + CONTROL.onClickSelf) === b.box && u32(c + CONTROL.onClick) && u8(c + CONTROL.visible)),
      'the info box has no Confirm button');
    call(u32(ok + CONTROL.onClick), b.box, ok);
    return { confirmed: b.text, open: infoBoxes().map(({ index: i, text: t }) => ({ index: i, text: t })) };
  }

  // The target window a click on an entity opens; the client then shows the entity's bars at the top.
  const selectEntity = (e) => call(resolve().select, need(obj('mateManager'), 'no mate manager'), e, 0x78, [1, 1, 0]);
  const standing = () => { if (u8(player() + MGR.sitting)) throw new Error('the character is sitting: call rest to stand up first'); };

  let scratch = 0;
  const RECORD_BYTES = 32;
  const scratchRecord = () => {
    scratch ||= call(need(resolve().newString, 'string allocator not found in this build'), RECORD_BYTES);
    HEAPU8.fill(0, scratch, scratch + RECORD_BYTES);
    return scratch;
  };

  const actions = {
    // What a double click on the item in the inventory does: wear equipment; use potions, scrolls, wings, boxes, quest items.
    use_item({ vnum, pocket, slot }) {
      const found = inventoryItems().find(({ item, def }) => (vnum !== undefined && vnum !== null
        ? i32(def + 0x30) === vnum : s8(item + 0x1c) === pocket && s16(item + 0x1e) === slot));
      const { item, def } = need(found, vnum !== undefined && vnum !== null ? `no item ${vnum} in the inventory` : `no item in pocket ${pocket} slot ${slot}`);
      // u_i names its user from an entity reference that, while the character is dead, can point at someone else.
      const me = ptr(player() + MGR.entity);
      if (!me || s8(me + ENT.hp) <= 0) throw new Error('the character is dead: revive first');
      if (dialogs().some((d) => [d.text, d.yes, d.no].some((t) => t.includes('#revival')))) throw new Error('a revival box is open: answer it first');
      const user = need(obj('itemUser'), 'item user not found in this build');
      if (u8(user + MGR.kind) !== 1 || i32(user + MGR.id) !== i32(me + ENT.id))
        throw new Error(`the client would use the item as entity ${i32(user + MGR.id)} of kind ${u8(user + MGR.kind)}, not the character: not used`);
      const rec = scratchRecord();
      dv().setUint32(rec, item, true);
      // The record's source: 0 wears an equipment item, 1 (the worn-equipment source) would take it off; other pockets use 1.
      HEAPU8[rec + 4] = s8(item + 0x1c) === 0 ? 0 : 1;
      dv().setInt16(rec + 6, s8(item + 0x1c), true);
      dv().setInt16(rec + 8, s16(item + 0x1e), true);
      call(need(resolve().useItem, 'use item code not found in this build'), need(obj('game'), 'not in the world'), rec);
      return { used: { vnum: i32(def + 0x30), name: str(ptr(def + 0x38)), pocket: s8(item + 0x1c), slot: s16(item + 0x1e) } };
    },
    // Press the box's own Yes or No button.
    answer({ index, text, yes }) {
      const pool = need(obj('dialogs'), 'no dialog pool');
      const shown = dialogs();
      if (!shown.length) throw new Error('no dialog is open');
      const has = (d) => [d.text, d.yes, d.no].some((t) => t.toLowerCase().includes(text.toLowerCase()));
      const d = need(text ? shown.find(has) : index === undefined || index === null ? shown[0] : shown.find((x) => x.index === index),
        `no open dialog ${text ? `contains "${text}"` : `has index ${index}`}; open: ${shown.map((x) => `${x.index} "${x.text}"`).join(', ')}`);
      const box = ptr(ptr(pool + 0xc) + d.index * 4);
      const buttons = need(dialogButtons(box), 'dialog buttons not found');
      call(resolve().dialogButton, box, yes ? buttons.yes : buttons.no);
      return { answered: d, choice: yes ? 'yes' : 'no' };
    },
    // A floor click also orders the mates in control to the cell; their ptctl is what makes them follow.
    walk({ x, y }) {
      const mgr = player();
      call(resolve().preWalk, mgr);
      const cell = ((y & 0xffff) << 16) | (x & 0xffff), ordered = matesInControl();
      const order = ordered.length && need(resolve().mateClickMove, 'mate click order not found');
      call(resolve().walk, mgr, cell, 0, [1]);
      if (order) call(order, obj('mateManager'), cell >>> 0);
      return { mates: ordered.map(({ ai, e }) => ({ id: i32(e + ENT.id), stance: u8(ai + MATE.stance) })) };
    },
    select({ id, kind }) { selectEntity(need(entity(id, kind), `no ${kind ?? 'entity'} ${id} on this map`)); },
    // What a click on a monster, NPC or player does: select it, walk up to it, then attack or talk with the armed skill.
    interact({ id, kind }) {
      const e = need(entity(id, kind), `no ${kind ?? 'entity'} ${id} on this map`);
      standing();
      // A talk window left open (a time-space guide's line) swallows the next NPC's menu.
      closeNpcDialog();
      if (u8(e + ENT.kind) !== 3) selectEntity(e);
      call(resolve().interact, player(), e);
    },
    // onSelf casts at the character itself, as arming the skill and then clicking yourself does; the client cannot
    // select its own character, so this goes through the click alone.
    skill({ castId, target, onSelf }) {
      const s = need(skillDef(castId), `skill ${castId} not learned`);
      const ui = need(obj('skillUi'), 'no skill bar');
      if (onSelf) {
        if (!s.ready) throw new Error(`skill ${castId} is on cooldown`);
        standing();
        call(resolve().armSkill, ui, s.def, 1);
        call(resolve().interact, player(), need(ptr(player() + MGR.entity), 'not in the world'));
        return;
      }
      const e = target ? need(entity(target), `no entity ${target} on this map`) : 0;
      const def = s.def, ground = u8(def + SKILL.target) === 3, range = u8(def + SKILL.range);
      standing();
      if (!s.ready) throw new Error(`skill ${castId} is on cooldown`);
      if (e && range && u8(def + SKILL.self) !== 2) {
        const me = ptr(player() + MGR.entity), d = cells({ x: u16(me + ENT.x), y: u16(me + ENT.y) }, { x: u16(e + ENT.x), y: u16(e + ENT.y) });
        if (d > range) throw new Error(`target ${target} is ${d} cells away and the skill reaches ${range}: walk closer first`);
      }
      if (e && u8(e + ENT.kind) !== 3) selectEntity(e);
      if (ground && e) {
        const scene = obj('scene');
        dv().setUint16(scene + SCENE.groundX, u16(e + ENT.x), true);
        dv().setUint16(scene + SCENE.groundY, u16(e + ENT.y), true);
      }
      call(resolve().armSkill, ui, def, s.ready ? 1 : 0);
      if (e && range !== 0 && u8(def + SKILL.self) !== 2) call(resolve().interact, player(), e);
    },
    pickup({ id }) {
      call(resolve().pickup, player(), need(findIn(sceneList('items'), id), `no item ${id} on the ground`));
    },
    collect({ id }) {
      call(resolve().collect, player(), need(findIn(sceneList('npcs'), id), `no NPC ${id} on this map`));
    },
    // What a click on a monster orders the mates in control: the mate attacks it until it dies or a new order comes.
    pet_attack({ target, pet }) {
      const e = need(findIn(sceneList('monsters'), target), `no monster ${target} on this map`);
      return orderMates(pet, 'attack', (ai) => {
        call(resolve().mateAttack, ai, e);
        return { ordered: u8(ai + MATE.order) === MATE_ORDER_ATTACK };
      });
    },
    // What a floor click orders the mates in control: the mate walks to the cell.
    pet_move({ x, y, pet }) { return moveMates(x, y, pet); },
    // What a click on one of the player's own mates does: that mate comes in control, so floor clicks move it.
    pet_select({ pet }) { selectMate(pet); return mates(); },
    // The reward window's Draw Item button: a talk window left open would swallow the click, so it is closed first.
    draw_item() {
      const w = need(obj('rewardWindow'), 'no reward window');
      if (!u8(w + REWARD.visible)) throw new Error('the reward window is not open');
      if (u8(w + REWARD.drawn)) throw new Error('the item was already drawn in this window');
      closeNpcDialog();
      call(resolve().drawItem, w, need(ptr(w + REWARD.buttons), 'the reward window has no Draw Item button'));
      return { drawn: !!u8(w + REWARD.drawn) };
    },
    rest() { call(resolve().rest, need(obj('skillUi'), 'no skill bar')); },
  };

  // The mate list holds one AI record per mate the client drives; its tick sends their suctl and ptctl.
  const MATE = { entity: 0x7c, order: 0x11, stance: 0x30 };
  // Stances in which the client's own click orders leave the mate alone.
  const MATE_BUSY = { attack: [2, 9, 10, 13, 14, 15, 16], move: [9, 10, 13, 14, 15, 16] };
  const MATE_ORDER_ATTACK = 2, MATE_MIN_HP = 10;
  function mateList() {
    const l = obj('mates'), out = [];
    for (let i = 0, n = listCount(l); i < n; i++) {
      const ai = listItem(l, i), e = ai && ptr(ai + MATE.entity);
      if (e) out.push({ ai, e });
    }
    return out;
  }
  // The mates a click orders: those the player clicked on, not every mate the client drives.
  const MATE_CONTROL = { record: 0x40, list: 0x2c };
  function matesInControl() {
    const mgr = obj('mateManager'), rec = mgr ? ptr(mgr + MATE_CONTROL.record) : 0, l = rec ? ptr(rec + MATE_CONTROL.list) : 0;
    const ais = new Set();
    for (let i = 0, n = l ? listCount(l) : 0; i < n; i++) ais.add(listItem(l, i));
    return mateList().filter(({ ai }) => ais.has(ai));
  }
  function mates() {
    const controlled = new Set(matesInControl().map(({ ai }) => ai));
    return mateList().map(({ ai, e }) => ({ ...entityInfo(e), order: u8(ai + MATE.order), stance: u8(ai + MATE.stance), inControl: controlled.has(ai) }));
  }
  const moveMates = (x, y, pet) => orderMates(pet, 'move', (ai) => {
    call(resolve().mateStop, ai);
    call(resolve().mateMove, ai, ((y & 0xffff) << 16 | (x & 0xffff)) >>> 0, 0, [1, 1]);
    return { ordered: true };
  });
  function selectMate(pet) {
    const m = need(mateList().find(({ e }) => i32(e + ENT.id) === pet), `no mate ${pet} is out`);
    const rec = need(ptr(need(obj('mateManager'), 'no mate manager') + MATE_CONTROL.record), 'no mate control record');
    call(need(resolve().mateSelect, 'mate click not found'), rec, m.e);
  }
  // Runs the order on each chosen mate a click would order, and reports the ones it would skip. A chosen mate is
  // clicked on first, as the player does before giving it an order.
  function orderMates(pet, kind, order) {
    if (pet) selectMate(pet);
    const all = matesInControl();
    if (!all.length) throw new Error('no mate is in control: click one with pet_select first');
    const chosen = pet ? all.filter(({ e }) => i32(e + ENT.id) === pet) : all;
    if (!chosen.length) throw new Error(`no mate ${pet} is out`);
    return chosen.map(({ ai, e }) => {
      const id = i32(e + ENT.id), stance = u8(ai + MATE.stance);
      if (MATE_BUSY[kind].includes(stance)) return { id, ordered: false, reason: `busy (stance ${stance})` };
      if (kind === 'attack' && s8(e + ENT.hp) <= MATE_MIN_HP) return { id, ordered: false, reason: 'HP at 10 % or less' };
      return { id, ...order(ai) };
    });
  }

  const REWARD = { visible: 0x18, buttons: 0x15c, drawn: 0x1a0 };
  function rewardWindow() {
    const w = obj('rewardWindow');
    return { open: !!(w && u8(w + REWARD.visible)), drawn: !!(w && u8(w + REWARD.drawn)) };
  }

  // The talk window's lines are a dynamic array; each holds its text and the command a click on it sends.
  const NPC_DIALOG = { visible: 0x18, close: 0x50, lines: 0xe4 };
  const TALK_LINE = { visible: 0x18, text: 0x118, command: 0x128 };
  const npcDialogOpen = () => { const w = obj('npcDialog'); return !!(w && u8(w + NPC_DIALOG.visible)); };
  function talkLines() {
    const w = obj('npcDialog'), arr = w ? ptr(w + NPC_DIALOG.lines) : 0, out = [];
    for (let i = 0, n = arr ? Math.min(Math.max(i32(arr - 4), 0), 64) : 0; i < n; i++) {
      const line = ptr(arr + 4 * i);
      if (line && u8(line + TALK_LINE.visible)) out.push({ line, text: wideString(ptr(line + TALK_LINE.text)), command: delphiString(ptr(line + TALK_LINE.command)) });
    }
    return out;
  }
  function talkOptions() {
    return npcDialogOpen() ? talkLines().map(({ text, command }, index) => ({ index, text, command })) : [];
  }
  function chooseTalk({ index, text }) {
    if (!npcDialogOpen()) throw new Error('no NPC talk window is open');
    const lines = talkLines();
    const pick = text ? lines.find((l) => l.text.includes(text)) : lines[index];
    need(pick, text ? `no talk option contains "${text}"` : `no talk option ${index}`);
    call(resolve().talkOption, obj('npcDialog'), pick.line);
    return { text: pick.text, command: pick.command, stillOpen: npcDialogOpen(), offer: offer() };
  }
  const OFFER = { visible: 0x18, buttons: 0x104, command: 0x11c };
  function offer() {
    const w = obj('offerWindow');
    return w && u8(w + OFFER.visible) ? { open: true, command: delphiString(ptr(w + OFFER.command)) } : { open: false };
  }
  function answerOffer({ accept }) {
    const w = obj('offerWindow');
    if (!w || !u8(w + OFFER.visible)) throw new Error('no offer window is open');
    const command = delphiString(ptr(w + OFFER.command));
    call(resolve().offerButton, w, need(ptr(w + OFFER.buttons + (accept ? 0 : 4)), 'the offer window has no such button'));
    return { command, accepted: !!accept };
  }

  // The last line is the one that ends the talk (End Dialogue): pressing it sends what the server waits for, such as
  // the n_run that spawns a time-space room. Only a window whose last page has no line is closed without a command.
  function closeNpcDialog() {
    if (!npcDialogOpen()) return false;
    const w = obj('npcDialog');
    // End Dialogue is only on the last page; the X on an earlier page closes the window without telling the server.
    const lastPage = resolve().talkPage;
    if (!talkLines().length && lastPage && button(w, lastPage, TALK_BUTTON.last)) press(w, lastPage, TALK_BUTTON.last, 'last page');
    const lines = talkLines();
    if (lines.length) return chooseTalk({ index: lines.length - 1 });
    call(u32(u32(w) + NPC_DIALOG.close), w, 0);
    return true;
  }

  // A control's children are a TList at +0x20; a button keeps its tag at +0x60 and its OnClick (code, object) at +0xb8.
  const CONTROL = { visible: 0x18, children: 0x20, tag: 0x60, onClick: 0xb8, onClickSelf: 0xbc };
  // The children of a window, breadth first, the way a click reaches them.
  function* controls(window) {
    const seen = new Set([window]);
    for (let queue = [window], head = 0; head < queue.length && head < 4096; head++) {
      const list = ptr(queue[head] + CONTROL.children);
      for (let i = 0, n = listCount(list); i < n; i++) {
        const c = listItem(list, i);
        if (!c || seen.has(c)) continue;
        seen.add(c);
        yield c;
        queue.push(c);
      }
    }
  }
  // The window's own button wired to handler with this tag, found the way a click reaches it.
  function button(window, handler, tag) {
    for (const c of controls(window))
      if (u32(c + CONTROL.onClick) === handler && u32(c + CONTROL.onClickSelf) === window && i32(c + CONTROL.tag) === tag) return c;
    return 0;
  }
  const press = (window, handler, tag, what) => {
    need(handler, `${what} code not found in this build`);
    call(handler, window, need(button(window, handler, tag), `the window has no ${what} button`));
  };

  // The talk window shows its text a page at a time; End Dialogue and the other lines appear on the last page.
  // +0xfc counts one more than the pages shown.
  const TALK_PAGES = { count: 0xfc, page: 0x100 };
  const TALK_BUTTON = { next: 2, last: 3 };
  const talkPages = (w) => ({ page: i32(w + TALK_PAGES.page) + 1, pages: Math.max(i32(w + TALK_PAGES.count) - 1, 1) });
  function talkPage({ last }) {
    if (!npcDialogOpen()) throw new Error('no NPC talk window is open');
    const w = obj('npcDialog'), before = talkPages(w);
    press(w, resolve().talkPage, last ? TALK_BUTTON.last : TALK_BUTTON.next, last ? 'last page' : 'next page');
    return { before, after: npcDialogOpen() ? talkPages(w) : null, stillOpen: npcDialogOpen(), options: talkOptions() };
  }

  // The window rbr opens at a time-space stone.
  const TIME_SPACE_BUTTON = { start: 0, record: 1 };
  const timeSpaceOpen = () => { const w = obj('timeSpaceWindow'); return !!(w && u8(w + CONTROL.visible)); };
  function timeSpaceStart({ record }) {
    if (!timeSpaceOpen()) throw new Error('the time-space window is not open');
    press(obj('timeSpaceWindow'), resolve().timeSpaceButton, record ? TIME_SPACE_BUTTON.record : TIME_SPACE_BUTTON.start,
      record ? 'record' : 'START');
    return { pressed: record ? 'record' : 'start', stillOpen: timeSpaceOpen() };
  }

  // The quest panel: a count byte at +0xb0, then one 0x4e-byte record per quest from +0xb1 (slot, quest id), and the
  // selected index at +0x4f8.
  const QUEST_BUTTON_TAG = 2;
  const QUEST = { count: 0xb0, first: 0xb1, size: 0x4e, slot: 0x00, id: 0x04, selected: 0x4f8 };
  const questPanel = () => {
    const holder = obj('questWindow'), offset = resolve().questPanel;
    return need(holder && offset ? ptr(holder + offset) : 0, 'no quest panel');
  };
  function quests() {
    const w = questPanel(), out = [], selected = i32(w + QUEST.selected);
    for (let i = 0, n = Math.min(u8(w + QUEST.count), 32); i < n; i++) {
      const q = w + QUEST.first + i * QUEST.size;
      out.push({ index: i, slot: i32(q + QUEST.slot), quest: i32(q + QUEST.id), selected: i === selected });
    }
    return out;
  }
  function questButton({ slot, quest }) {
    const w = questPanel(), list = quests();
    const pick = need(list.find((q) => (quest !== undefined && quest !== null ? q.quest === quest : q.slot === slot)),
      `no quest ${quest ?? `in slot ${slot}`}; the panel holds ${list.map((q) => `${q.quest} (slot ${q.slot})`).join(', ') || 'none'}`);
    call(need(resolve().questSelect, 'quest selection code not found in this build'), w, pick.index);
    if (i32(w + QUEST.selected) !== pick.index) throw new Error(`the client did not select quest ${pick.quest}`);
    press(w, resolve().questButton, QUEST_BUTTON_TAG, 'Reward / Give up');
    return { quest: pick.quest, slot: pick.slot, dialogs: dialogs() };
  }

  // The NosBazaar window: its Name field, the page it asks for and the flags it holds while it waits for an answer, read
  // from the code that uses them.
  function bazaar() {
    const { bazaarWindow, bazaarSearch, bazaarPage } = resolve();
    need(bazaarSearch && bazaarPage, 'NosBazaar search code not found in this build');
    const w = need(ptr(bazaarWindow), 'no NosBazaar window');
    return { w, name: u32(bazaarSearch + 0x4b), page: u32(bazaarPage + 5), waiting: [u32(bazaarPage + 14), u32(bazaarPage + 23)],
      search: (bazaarPage + 45 + i32(bazaarPage + 41)) >>> 0 };
  }
  const bazaarOpen = () => { const w = ptr(resolve().bazaarWindow); return !!(w && u8(w + CONTROL.visible)); };

  // A WideString the client's own code can copy: UTF-16 with its byte length in front.
  const NAME_CHARS = 100;
  let wideScratch = 0;
  function wideText(text) {
    if (text.length > NAME_CHARS) throw new Error(`at most ${NAME_CHARS} characters`);
    wideScratch ||= call(need(resolve().newString, 'string allocator not found in this build'), 4 + 2 * NAME_CHARS + 2);
    const p = wideScratch + 4;
    dv().setUint32(p - 4, 2 * text.length, true);
    for (let i = 0; i < text.length; i++) dv().setUint16(p + 2 * i, text.charCodeAt(i), true);
    dv().setUint16(p + 2 * text.length, 0, true);
    return p;
  }

  // Types the name into the Name field, then presses Search for the first page, or for a later page does what the page
  // arrows do: set the page and run the window's search, which asks for it.
  function bazaarSearch({ name = '', page = 0 }) {
    if (!bazaarOpen()) throw new Error('the NosBazaar window is not open');
    if (!Number.isInteger(page) || page < 0) throw new Error('page counts from 0');
    const b = bazaar(), setText = need(resolve().setEditText, 'edit field code not found in this build');
    if (b.waiting.some((o) => u8(b.w + o))) throw new Error('the NosBazaar window still waits for the answer to its last request');
    const edit = need(ptr(b.w + b.name), 'the NosBazaar window has no Name field');
    call(setText, edit, wideText(name));
    if (page === 0) press(b.w, resolve().bazaarSearch, 0, 'Search');
    else {
      dv().setInt32(b.w + b.page, page, true);
      call(b.search, b.w, 0);
    }
    return { name: wideString(ptr(edit + u8(setText + 32))), page: i32(b.w + b.page), waiting: b.waiting.some((o) => !!u8(b.w + o)) };
  }

  const pressTab = (window, handler, tab) => {
    const t = button(window, handler, tab);
    if (t) call(handler, window, t);
    return !!t;
  };

  // An item slot keeps the item at +0xb0 and its kind at +0xb4 (2 in the inventory); a drop onto a slot calls the
  // method at +0x80 with the slot's owner (+0x84) and the dragged slot.
  const ITEM_SLOT = { record: 0xb0, kind: 0xb4, onDrop: 0x80, onDropSelf: 0x84 };
  const BAZAAR_TAB = { list: 1 };
  // What a drag from the inventory onto the List tab's item slot, the amount in the box that opens for a stack, the
  // price per unit typed into its field and the List button do. The client checks them all and sends c_reg.
  function bazaarList({ pocket, slot, amount = 1, price }) {
    if (!bazaarOpen()) throw new Error('the NosBazaar window is not open');
    if (!Number.isInteger(amount) || amount < 1) throw new Error('amount is a whole number from 1');
    if (!Number.isInteger(price) || price < 1) throw new Error('price is the gold per unit, a whole number from 1');
    const api = resolve(), w = obj('bazaarWindow'), inv = need(obj('inventory'), 'not in the world');
    const register = need(api.bazaarRegister, 'NosBazaar List code not found in this build');
    const setText = need(api.setEditText, 'edit field code not found in this build');
    need(api.tabStrip.some((h) => pressTab(w, h, BAZAAR_TAB.list)), 'the NosBazaar window has no List tab');
    need(pressTab(inv, need(api.inventoryTab, 'inventory tab code not found in this build'), pocket), `the inventory has no pocket ${pocket}`);
    const from = need([...controls(inv)].find((c) => u8(c + ITEM_SLOT.kind) === 2 && ptr(c + ITEM_SLOT.record)
      && s8(ptr(c + ITEM_SLOT.record) + 0x1c) === pocket && s16(ptr(c + ITEM_SLOT.record) + 0x1e) === slot),
      `no item shown in pocket ${pocket} slot ${slot} (scroll the inventory to it)`);
    const item = ptr(from + ITEM_SLOT.record), def = ptr(item + 0x08);
    const target = need(ptr(w + u32(register + 0x3f)), 'the List tab has no item slot');
    if (u32(target + ITEM_SLOT.onDropSelf) !== w) throw new Error('the List tab item slot does not drop into the NosBazaar window');
    call(u32(target + ITEM_SLOT.onDrop), w, from);
    const box = obj('saleAmountBox');
    if (box && u8(box + CONTROL.visible) && u32(box + AMOUNT_BOX.okSelf) === w) {
      const edit = need(ptr(box + AMOUNT_BOX.edit), 'the sale amount box has no amount field');
      call(setText, edit, wideText(String(amount)));
      pressBoxOk(box, edit);
    } else if (amount > 1) throw new Error(`${str(ptr(def + 0x38))} is not a stack: no amount box opened, so only 1 can be listed`);
    call(setText, need(ptr(w + u32(register + 0x8c)), 'the List tab has no price field'), wideText(String(price)));
    press(w, register, 5, 'List');
    return { item: { vnum: i32(def + 0x30), name: str(ptr(def + 0x38)), pocket, slot }, amount, price, dialogs: dialogs() };
  }

  // The Postbox keeps its received parcels in the list at +0xf8, one row per parcel; a row's record (+0xe8) starts with
  // the parcel id.
  const POSTBOX = { received: 0xf8 }, PARCEL_ROW = { record: 0xe8 };
  function parcelRows() {
    const w = need(obj('postbox'), 'no Postbox'), handler = need(resolve().parcelReceive, 'parcel Receive code not found in this build');
    const list = need(ptr(w + POSTBOX.received), 'the Postbox has no received-parcel list'), rows = [], seen = new Set([list]);
    for (let queue = [list], head = 0; head < queue.length && head < 4096; head++) {
      const children = ptr(queue[head] + CONTROL.children);
      for (let i = 0, n = listCount(children); i < n; i++) {
        const c = listItem(children, i);
        if (!c || seen.has(c)) continue;
        seen.add(c);
        if (u32(c + CONTROL.onClick) === handler) {
          const row = u32(c + CONTROL.onClickSelf), record = ptr(row + PARCEL_ROW.record);
          if (record) rows.push({ id: (u16(record) << 16) >> 16, shown: !!u8(row + CONTROL.visible), row, receive: c });
        } else queue.push(c);
      }
    }
    return rows;
  }
  const parcels = () => ({ open: !!u8(obj('postbox') + CONTROL.visible), parcels: parcelRows().map(({ id, shown }) => ({ id, shown })) });
  function parcelButton({ id, remove }) {
    const rows = parcelRows(), pick = need(rows.find((r) => r.shown && r.id === id),
      `no received parcel ${id} is listed; the Postbox shows ${rows.filter((r) => r.shown).map((r) => r.id).join(', ') || 'none'}`);
    if (remove) {
      const handler = need(resolve().parcelDelete, 'parcel delete code not found in this build');
      call(handler, pick.row, need(findButton(pick.row, handler), 'the row has no delete button'));
      return { id, deleting: true, dialogs: dialogs() };
    }
    call(resolve().parcelReceive, pick.row, pick.receive);
    return { id, received: true, dialogs: dialogs() };
  }
  function findButton(window, handler) {
    const list = ptr(window + CONTROL.children);
    for (let i = 0, n = listCount(list); i < n; i++) { const c = listItem(list, i); if (c && u32(c + CONTROL.onClick) === handler) return c; }
    return 0;
  }

  // An NPC shop window shows its entries in a grid of slot controls and moves the grid a row at a time through its scroll
  // bar's OnChange (+0x80, object +0x84). The item shop and the skill shop lay the grid out at different offsets. A slot
  // keeps its record at +0xb0 and the action that a click on it runs at +0xa0 (object +0xa4): for an item it opens the
  // amount box, for a skill it asks to learn it. An item record is laid out like an inventory item: the definition at
  // +0x08 (vnum +0x30, name +0x38) and the shop slot at +0x1e; a skill record keeps the skill definition at +0x08 and
  // the skill vnum at +0x1e and whether the character may learn it at +0x11.
  // The Skill Academy window (the Academy's class skills tab) has two grids: the basic skills, and below them the plus
  // skills of the basic skill last selected, at most 10 without a count of their own. A slot's +0x98 action (object
  // +0x9c) selects its basic skill and fills the plus grid.
  const skillEntry = (record) => ({ vnum: s16(record + 0x1e), name: str(ptr(ptr(record + 0x08) + SKILL.name)), learnable: !!u8(record + 0x11) });
  const SHOPS = {
    items: { window: 'shopWindow', columns: 0xc8, count: 0xca, slots: 0xcc, scroll: 0x12c,
      entry: (record) => { const def = ptr(record + 0x08); return { slot: s16(record + 0x1e), vnum: i32(def + 0x30), name: str(ptr(def + 0x38)) }; } },
    skills: { window: 'skillShopWindow', columns: 0x128, count: 0x12a, slots: 0xc8, scroll: 0x130, entry: skillEntry },
    academy: { window: 'skillAcademyWindow', columns: 0x118, count: 0x11a, slots: 0xc8, scroll: 0x124, entry: skillEntry },
    academyPlus: { window: 'skillAcademyWindow', columns: 0x13c, slots: 0x140, shown: 10, scroll: 0x128, entry: skillEntry },
  };
  const ACADEMY_SELECT = { action: 0x98, actionSelf: 0x9c };
  const SHOP_SLOT = { record: 0xb0, action: 0xa0, actionSelf: 0xa4 };
  const SCROLL = { onChange: 0x80, onChangeSelf: 0x84 };
  // The amount box an item opens: its amount field (+0xbc) and the OK action (+0x30, object +0x34).
  const AMOUNT_BOX = { edit: 0xbc, ok: 0x30, okSelf: 0x34 };
  // The OK button runs the action and closes the box; the arrows beside the amount share one handler.
  function pressBoxOk(box, edit) {
    const clicks = [...controls(box)].filter((c) => c !== edit && u32(c + CONTROL.onClick) && u32(c + CONTROL.onClickSelf) === box);
    const ok = need(clicks.find((c) => clicks.every((o) => o === c || u32(o + CONTROL.onClick) !== u32(c + CONTROL.onClick))),
      'the amount box has no OK button');
    call(u32(ok + CONTROL.onClick), box, ok);
  }
  const shopOpen = (kind) => { const w = obj(SHOPS[kind].window); return !!(w && u8(w + CONTROL.visible)); };
  function shownEntries(kind, w) {
    const layout = SHOPS[kind], out = [];
    for (let i = 0, n = Math.min(layout.shown ?? u8(w + layout.count), 64); i < n; i++) {
      const widget = ptr(w + layout.slots + 4 * i), record = widget ? ptr(widget + SHOP_SLOT.record) : 0;
      if (record) out.push({ ...layout.entry(record), widget });
    }
    return out;
  }
  function scrollShop(kind, w, row) {
    const bar = need(ptr(w + SHOPS[kind].scroll), 'the shop window has no scroll bar');
    call(need(u32(bar + SCROLL.onChange), 'the shop scroll bar has no handler'), u32(bar + SCROLL.onChangeSelf), bar, row);
  }
  // Every entry of the shop, read by moving the grid through its rows as the scroll bar does, then back to the top.
  function shopEntries(kind) {
    const w = need(shopOpen(kind) && obj(SHOPS[kind].window), `no NPC ${kind === 'items' ? '' : 'skill '}shop window is open`);
    const key = kind === 'items' ? 'slot' : 'vnum', entries = new Map();
    for (let row = 0; row < 256; row++) {
      scrollShop(kind, w, row);
      const shown = shownEntries(kind, w), before = entries.size;
      shown.forEach((e, i) => entries.has(e[key]) || entries.set(e[key], { ...e, index: row * Math.max(u8(w + SHOPS[kind].columns), 1) + i }));
      if (entries.size === before || shown.length < (SHOPS[kind].shown ?? u8(w + SHOPS[kind].count))) break;
    }
    scrollShop(kind, w, 0);
    return { w, entries: [...entries.values()] };
  }
  // Scrolls the entry into view and runs its slot's click action, as the player does.
  function clickEntry(kind, w, entry, matches, action = SHOP_SLOT) {
    scrollShop(kind, w, Math.floor(entry.index / Math.max(u8(w + SHOPS[kind].columns), 1)));
    const shown = need(shownEntries(kind, w).find(matches), 'the shop did not show the entry');
    call(need(u32(shown.widget + action.action), 'the shop slot has no action'), u32(shown.widget + action.actionSelf), shown.widget);
  }
  const listEntries = (kind) => shopEntries(kind).entries.map(({ widget, index, ...e }) => e);
  // Selects a basic skill of the Skill Academy as a click on it does, which shows its plus skills.
  function selectAcademySkill(w, basic) {
    clickEntry('academy', w, basic, (e) => e.vnum === basic.vnum, ACADEMY_SELECT);
    return shopEntries('academyPlus').entries;
  }
  // Every basic skill of the Skill Academy, then the plus skills of each, with the basic skill they upgrade.
  function academyEntries() {
    const { w, entries } = shopEntries('academy');
    const plus = entries.flatMap((basic) => selectAcademySkill(w, basic).map((e) => ({ ...e, basic: basic.vnum })));
    return { w, entries, plus };
  }
  function academy() {
    if (!shopOpen('academy')) return { academyOpen: false, academy: [], academyPlus: [] };
    const strip = ({ widget, index, ...e }) => e;
    const { entries, plus } = academyEntries();
    return { academyOpen: true, academy: entries.map(strip), academyPlus: plus.map(strip) };
  }
  const shop = () => ({ open: shopOpen('items'), items: shopOpen('items') ? listEntries('items') : [],
    skillsOpen: shopOpen('skills'), skills: shopOpen('skills') ? listEntries('skills') : [], ...academy() });
  // Opens the item's amount box and presses its OK, as the player does: the client fills in the shop and the slot and sends buy.
  function shopBuy({ slot, amount = 1 }) {
    if (!Number.isInteger(amount) || amount < 1) throw new Error('amount is a whole number from 1');
    const { w, entries } = shopEntries('items');
    const pick = need(entries.find((e) => e.slot === slot),
      `the shop sells nothing in slot ${slot}; it has ${entries.map((e) => `${e.slot} ${e.name}`).join(', ') || 'nothing'}`);
    clickEntry('items', w, pick, (e) => e.slot === slot);
    const box = obj('amountBox');
    if (!box || !u8(box + CONTROL.visible)) throw new Error('the amount box did not open');
    const edit = need(ptr(box + AMOUNT_BOX.edit), 'the amount box has no amount field');
    call(need(resolve().setEditText, 'edit field code not found in this build'), edit, wideText(String(amount)));
    // The amount box buys whatever the clicked slot shows when OK is pressed, so the list stays scrolled until then.
    pressBoxOk(box, edit);
    scrollShop('items', w, 0);
    return { slot, vnum: pick.vnum, name: pick.name, amount, dialogs: dialogs() };
  }
  // A click on a skill the character may learn asks to confirm; Yes sends buy with the skill.
  // The Skill Academy's plus skills show only under their basic skill, which is selected first.
  function shopLearn({ vnum }) {
    const missing = (names) => `the skill shop has no skill ${vnum}; it has ${names.map((e) => `${e.vnum} ${e.name}`).join(', ') || 'nothing'}`;
    const matches = (e) => e.vnum === vnum;
    let pick;
    if (shopOpen('skills')) {
      const { w, entries } = shopEntries('skills');
      pick = need(entries.find(matches), missing(entries));
      clickEntry('skills', w, pick, matches);
    } else {
      const { w, entries, plus } = academyEntries();
      pick = entries.find(matches);
      if (pick) clickEntry('academy', w, pick, matches);
      else {
        const upgrade = need(plus.find(matches), missing([...entries, ...plus]));
        pick = need(selectAcademySkill(w, entries.find((e) => e.vnum === upgrade.basic)).find(matches), 'the plus skill did not show');
        clickEntry('academyPlus', w, pick, matches);
      }
    }
    return { vnum, name: pick.name, learnable: pick.learnable, dialogs: dialogs() };
  }

  // What the game holds, for watching a long session: the wasm heap (its size, what is allocated in it and what is
  // free) and the parts of the game files kept (worker.js). mallinfo writes ten ints: uordblks is the eighth.
  function memory() {
    const at = wasmExports.malloc(40);
    wasmExports.mallinfo(at);
    const [used, free] = [u32(at + 28), u32(at + 32)];
    wasmExports.free(at);
    return { heap: HEAPU8.length, used, free, files: self.gameFileBytes?.() ?? 0 };
  }

  // ---- requests ----
  function serve(req) {
    switch (req.op) {
      case 'memory': return memory();
      case 'state': return state(req);
      case 'grid': return grid();
      case 'portals': return portals();
      case 'inventory': return inventory();
      case 'skills': return skills();
      case 'dialogs': return dialogs();
      case 'info_boxes': return infoBoxes().map(({ index, text }) => ({ index, text }));
      case 'info_confirm': return confirmInfo(req);
      case 'mates': return mates();
      case 'reward_window': return rewardWindow();
      case 'npc_dialog': return npcDialogOpen() ? { open: true, ...talkPages(obj('npcDialog')), options: talkOptions() } : { open: false, options: [] };
      case 'talk_choose': return chooseTalk(req);
      case 'offer': return offer();
      case 'answer_offer': return answerOffer(req);
      case 'close_npc_dialog': return { closed: closeNpcDialog() };
      case 'talk_page': return talkPage(req);
      case 'time_space_window': return { open: timeSpaceOpen() };
      case 'time_space_start': return timeSpaceStart(req);
      case 'quests': return quests();
      case 'quest_button': return questButton(req);
      case 'bazaar_window': return { open: bazaarOpen() };
      case 'bazaar_search': return bazaarSearch(req);
      case 'bazaar_list': return bazaarList(req);
      case 'parcels': return parcels();
      case 'shop': return shop();
      case 'shop_buy': return shopBuy(req);
      case 'shop_learn': return shopLearn(req);
      case 'parcel_button': return parcelButton(req);
      case 'api': return Object.fromEntries(Object.entries(resolve()).map(([k, v]) => [k, Array.isArray(v) ? v.map((a) => a >>> 0) : v >>> 0]));
      case 'read': {
        const n = Math.min(req.length >>> 0, 1 << 20);
        if (!inRange(req.address >>> 0, n)) throw new Error('address out of range');
        return { bytes: Array.from(HEAPU8.subarray(req.address >>> 0, (req.address >>> 0) + n)) };
      }
      case 'scan': return { address: scan(req.signature) };
      case 'call': return { eax: call(req.address >>> 0, req.eax >>> 0, req.edx >>> 0, req.ecx >>> 0, req.stack || []) };
      default:
        if (!Object.hasOwn(actions, req.op)) throw new Error(`unknown op ${req.op}`);
        return actions[req.op](req) ?? { ok: true };
    }
  }

  // Called by the game thread (hle_control.c) on every message-loop turn, so the idle path stays a single load.
  // A request being served is not served again from a message pump inside one of its client calls.
  let serving = false;
  self.controlPoll = () => {
    const seq = Atomics.load(head, 0);
    if (serving || seq === Atomics.load(head, 1)) return;
    let answer;
    serving = true;
    try {
      answer = { result: serve(JSON.parse(utf8.decode(body.slice(0, head[2])))) };
    } catch (e) {
      answer = { error: String(e?.message || e) };
    } finally {
      serving = false;
    }
    let bytes = encoder.encode(JSON.stringify(answer));
    if (bytes.length > body.length) bytes = encoder.encode(JSON.stringify({ error: 'answer too large' }));
    body.set(bytes);
    head[3] = bytes.length;
    Atomics.store(head, 1, seq);
    Atomics.notify(head, 1);
  };
})();
