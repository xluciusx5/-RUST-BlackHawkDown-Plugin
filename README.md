# Black Hawk Down (Rust Oxide Plugin)

[![Rust Game](https://img.shields.io/badge/Game-Rust-orange.svg)](https://rust.facepunch.com/)  
[![uMod / Oxide](https://img.shields.io/badge/uMod-Oxide-blue.svg)](https://umod.org/)  
[![License](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)  

---

A custom **PvP event plugin for Rust** inspired by *Black Hawk Down*.  
Players must fight to secure a crashed helicopter site, capture it as **Rangers**, and hold it long enough to extract the loot. All other players become **Hostiles** trying to overrun the site.

This plugin is standalone - no external dependencies required.

---

## Features

- **Crash Site Spawn**
  - Burning wreckage + smoke + fire effects
  - Locked loot crates that unlock upon extraction

- **Dynamic Zones**
  - **Inner Capture Ring (20m):** capture/hold area  
  - **Outer Skirmish Ring (55m):** staging area  
  - No TCs, turrets, SAMs, beds/bags inside zones  
  - Optional barricades/sandbags in outer ring

- **Capture & Hold Logic**
  - First team to hold inner circle for 30s = **Rangers**  
  - Must accumulate **X minutes (default 12)** of control time  
  - Contested if Hostiles enter, timer pauses  
  - If timer not met within 30m → **Hostiles win**

- **Rewards**
  - RP rewarded per hold interval  
  - Bonus RP for extraction or contesting  
  - Loot crate unlocks with configurable contents

- **Admin Commands**
  - `/bhd start` → start event at target location  
  - `/bhd stop` → end & cleanup event  
  - `/bhd status` → show event state  
  - `/bhd test` → spawn crash site + zones only

- **Data Persistence**
  - RP balances saved in `oxide/data/BlackHawkDown.json`  
  - Tracks kills near events, wins/losses, and RP totals

---

## Quick Start

1. Place `BlackHawkDown.cs` in your server’s `oxide/plugins/` folder.
2. Reload plugin:
   ```sh
   oxide.reload BlackHawkDown
