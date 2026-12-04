# PlcInspector.Avalonia

[![Build & Test](https://github.com/ihsanyamak/PlcInspector.Avalonia/actions/workflows/ci.yml/badge.svg)](https://github.com/ihsanyamak/PlcInspector.Avalonia/actions/workflows/ci.yml)
[![Avalonia 11](https://img.shields.io/badge/Avalonia%20UI-11.3-8B44AC)](https://avaloniaui.net/)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

Cross-platform **Avalonia 11** desktop commissioning utility for industrial automation engineers. Inspects live **Modbus TCP** registers across all **4 byte/word orders (`ABCD`, `CDAB`, `BADC`, `DCBA`)** simultaneously, probes **Siemens S7** PLCs over ISO-on-TCP, and analyzes **TIA Portal `.db`** offsets and SCADA/HMI address overlaps — complete with a **1-click built-in NModbus TCP Simulator** so you can try everything locally without hardware.

![PlcInspector.Avalonia Live Preview](docs/preview.png)

## Why This Tool Exists

During plant commissioning, integration engineers routinely lose hours guessing whether a third-party Modbus device encodes `Float32` values as `ABCD` (Big-Endian), `CDAB` (Word-Swap), `BADC` (Byte-Swap), or `DCBA` (Little-Endian), or hunting down overlapping `DBW`/`DBD` addresses between a Siemens TIA Portal Data Block and an external SCADA tag table. **PlcInspector** displays all 4 interpretations, raw hex, signed/unsigned 16-bit values, and a live 16-bit binary LED strip side by side in one lightweight desktop app.

## Features

- **Modbus TCP & Simultaneous 4-Endian Inspector**
  - Reads **FC03 (Holding Registers)** and **FC04 (Input Registers)** over TCP with configurable Host, Port, Slave ID, Start offset, Count, and 500 ms Auto-Poll.
  - Decodes every register pair side by side into **UInt16**, **Int16**, **Hex**, **Float32 (`ABCD`, `CDAB`, `BADC`, `DCBA`)**, **Int32 (`ABCD`, `CDAB`)**, and **16-Bit Binary**.
  - Interactive **16-Bit Binary LED Strip (`B15` → `B0`)** for inspecting status words and alarm bitmasks at a glance.
- **1-Click Built-In Modbus TCP Simulator (`127.0.0.1`)**
  - Spins up a real in-process `NModbus` TCP Slave on `127.0.0.1:5020` streaming live telemetry across all four endian formats (`[0..1] Float ABCD`, `[2..3] Float CDAB`, `[4..5] Int32 ABCD`, `[6] Status Bitmask`, `[7] Signed Int16`, `[8..9] Float BADC`, `[10..11] Float DCBA`).
- **Siemens S7 Live Tag Probe**
  - Connects to **S7-1500**, **S7-1200**, **S7-300**, and **S7-400** CPUs via `S7netplus` with automatic Rack/Slot defaults and per-tag round-trip latency and error isolation.
- **TIA Portal `.db` Offset & Conflict Analyzer**
  - Parses Non-Optimized SCL `.db` Data Blocks (including bit-packed `Bool`, 2-byte word/struct/array alignment, nested `STRUCT`, `Array[a..b]`, and `String[N]`), computes exact S7 addresses (`DBx.DBX/DBB/DBW/DBD`), audits external HMI/SCADA tag lists for byte/bit overlaps, and exports CSV.

## Quick Start

```bash
git clone https://github.com/ihsanyamak/PlcInspector.Avalonia.git
cd PlcInspector.Avalonia
dotnet run --project src/PlcInspector.App
```

Click **`▶ Start Built-In Simulator`** in the top toolbar to start live loopback Modbus TCP telemetry immediately — no PLC hardware required.

## Build & Test

```bash
dotnet build --configuration Release
dotnet test --configuration Release --no-build --verbosity normal
```

The `xUnit` suite spins up the real `EmbeddedModbusSimulator` on an ephemeral `127.0.0.1` TCP port and verifies end-to-end `ModbusLiveInspector` polling across all four endianness orders alongside Siemens `.db` offset layout and overlap detection tests.

## Author

Built by **[İhsan Yamak](https://github.com/ihsanyamak)** — Automation & Industrial Software Engineer.
