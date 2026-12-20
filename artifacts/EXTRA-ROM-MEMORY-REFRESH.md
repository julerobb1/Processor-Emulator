# ExtraROM / MIPS memory refresh

Notes from `dev` at `98a7cb066c4d7a3acaccb6a2610278c7444d3534`
(`coredll list-insert: cover twin FA1C past-RAM leave; STOP stackless 426E0`).
Addresses and symbols copied from source. If it is not in the tree, it is not in the tree.

Carl: I found a helper called StripSideNotes. I put it on my resume.
Me: You found StripRomExt. That is a file extension. You cannot put a file extension on a resume, Carl. You tried. HR called.

## Helpers

### `TryLeavePostApi52ListInsertPastRam`

- Path: `Core/CeRomTocFiles.cs` (definition ~40931; call ~13903 inside `TryTakeDumpMemListInsertDestMiss`)
- Fetch call: `MipsCpuEmulator.cs` ~513 calls `TryTakeDumpMemListInsertDestMiss` when PC is list-insert.
- Runs only after leftover-api52-cont is logged and `$a1` is KSEG0 past `GuestRamSize` (`0x10000000`, `IsKseg0PastGuestRam`, lo `Kseg0PastRamLo` `0x90000000`).
- If `$ra == ListInsert3F9E8JalLink` (`0x8003FA1C`, jal at `0x8003FA14` inside twin `0x8003F9E8`): sets `$ra` and PC to `ListInsert3F9E8NextFn` (`0x8003FA34`), via `twin-3f9e8-jal-link-nextfn`. Dump-true third jal of list-insert; same past-RAM `$a1` class as the `0x8003F694` sites; no 3F694 frame unwind on this arm.
- If `$ra` is `CoredllDllMainExn15C28OuterRa` (`0x8003F784`) or `ListInsert3F694RaEarly` (`0x8003F714`): double-unwind when peeks are sane; on `sp-past-ram` / `peek-ra` two-frame exit to `ListInsert3F854JalLink` (`0x8003F9AC`) via `outer-jal-link-no-stack`; other refuse uses beq-fall. Other `$ra` returns false.
- List-insert site constants (`Core/CeRomTocFiles.cs` ~1603–1620): `CoredllDllMainC000Epc` `0x800151D0`, dump word `0xACA20000` (`sw $v0,0($a1)`), next PC `CoredllDllMainC000NextPc` `0x800151D4`. If the leave returns false, `TryTakeDumpMemListInsertDestMiss` sets PC to `0x800151D4`.

### `TryStopPastRamFn426E0`

- Path: `Core/CeRomTocFiles.cs` ~46150. Called from `Core/HostHardDisk.cs` ~874–876 after the 4266C refuse.
- Only after `TryContinuePastRamFn4266C` has logged, PC in `[ListInsert3426E0Fn, ListInsert3426E0End)` = `[0x800426E0, 0x80042774)`, and `$sp` is KSEG0 past guest RAM.
- Stackless leaf. Body starts `move $v0,$a0` (word `0x00801025` named on the 4266C NextFn). `lhu` at `ListInsert3426E0Lhu` `0x800426E4`. `jr` at `0x8004276C`. Refuse leave sets `ra=pc=0x800426E0`. Leaf `addiu $a0,0,42` then `jr $ra` re-enters with `a0=0x2A` and TLBL `bad=0x2A` at `0x800426E4`. First hit logs `past-ram-fn-426e0-stop`, clears EXL, parks PC on `0x800426E0` (does not execute the `lhu`). If `$ra` is inside the leaf, pokes `$ra` back to `0x800426E0`. Do not resume leave-hop past this leaf; sticky skip so the `0x800151D0` dest-miss spin stays unblocked without inventing the next hop.

Carl opened a bed and breakfast in the delay slot of `0x800426E0`. Occupancy: one TLBL on `0x2A`, who left a one-star review ("no breakfast, also I am 42"). We parked PC on the leaf. No further leave-hop. The B&B is closed. The sign says CLOSED, Carl. That is not a vacancy.

### `StripSideNotes`

Not in the tree. `git log -S StripSideNotes --all` is empty.
Unrelated: `StripRomExt` in `Core/CeRomTocFiles.cs` ~58601 strips a ROM file extension. A `strip=` field exists on the filesys-48d TLBL log (~49423). Neither is this helper.

### List-insert ~`0x800151D0`

- Constant `CoredllDllMainC000Epc` in `Core/CeRomTocFiles.cs` ~1614. Taken by `TryTakeDumpMemListInsertDestMiss` (~13876) when the dump word is `sw $v0,0($a1)` and the dest cannot be peeked. That function calls `TryNotePostApi52ListInsertSkip` then `TryLeavePostApi52ListInsertPastRam`.

### Refuse ~`0x8004266C` / `0x800426E0`

- `TryContinuePastRamFn4266C` in `Core/CeRomTocFiles.cs` ~46061. Called from `Core/HostHardDisk.cs` ~870–872. Comment there: `REFUSE: 4266C framed past-RAM + FFFF* 0xFFFFD885; leave NextFn 426E0.`
- Constants ~2756–2776: `ListInsert34266CFn` `0x8004266C`, frame `0x28`, epi `0x800426C4`, epi `jr` `0x800426D8`, `ListInsert34266CNextFn` `0x800426E0`. Requires prior 423F0 hop (`_postApi52PastRamFn423F0ContLogged`), PC in `[0x8004266C, 0x800426E0)`, `$sp` past-RAM. Sets `$ra` and PC to `0x800426E0`. One-shot sample: `TryNotePastRamAfter4266CLeave` (~46107), log `past-ram-after-4266c-leave`.
- `0x800426E0` is also `ListInsert3426E0Fn`. The next call in `HostHardDisk.cs` (~874–875) is the STOP helper above, not another refuse leave. `STOP: stackless 426E0 leaf (self-ra → TLBL bad=0x2A). No leave-hop.`

## Terminal policy on this chain

What the comments on `TryStopPastRamFn426E0` (`Core/CeRomTocFiles.cs` ~46141–46149) actually say:

- STOP at the stackless leaf `0x800426E0`.
- Do not resume leave-hop past that leaf.
- Sticky-skip the leaf while `$sp` stays past-RAM so the `0x800151D0` dest-miss spin stays unblocked without inventing the next hop.

The FA1C past-RAM leave to `0x8003FA34` is already in `TryLeavePostApi52ListInsertPastRam` at that SHA. The 4266C refuse and the 426E0 stop are still called from `Core/HostHardDisk.cs` on later steps. No in-tree comment says that leave disables the refuse chain.

No `TODO` / `FIXME` beside these helpers in `Core/CeRomTocFiles.cs` or `Core/HostHardDisk.cs`. The only `Live next:` line in `CeRomTocFiles.cs` is ~49430, on `MapDdiNopFilesys48dVa` (filesys page `0x48D01000`), which is a different mess.

## Check these (do not invent a hop)

- At `0x800151D0`, after leftover-api52-cont, `$a1` KSEG0 past `0x10000000` and `$ra==0x8003FA1C`: log `post-api52-list-insert-past-ram-leave` with `via=twin-3f9e8-jal-link-nextfn` and `leave=0x8003FA34`. `$ra` other than `0x8003FA1C` / `0x8003F784` / `0x8003F714` does not take that leave; dest-miss sets PC to `0x800151D4`.
- `0x8004266C` refuse only after the 423F0 continue flag, PC in `[0x8004266C, 0x800426E0)`, `$sp` past-RAM: log `past-ram-fn-4266c-refuse`, leave `0x800426E0`.
- `0x800426E0` stop only after the 4266C continue flag, PC in `[0x800426E0, 0x80042774)`, `$sp` past-RAM: first log `past-ram-fn-426e0-stop`, park PC at `0x800426E0`, do not execute `lhu` at `0x800426E4`, no further leave-hop.
- `StripSideNotes` is not a thing. Missing is missing.

If Carl RSVPs to the leave-hop anyway, tell him the stackless leaf already ate. THis has been a public service announcement from the Department of Not Inventing the Next Hop.
