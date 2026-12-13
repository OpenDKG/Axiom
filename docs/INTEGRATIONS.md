# Optional Integrations (OriginTrail DKG, Umanitek Agent Blackbox & ThreatBridge)

Axiom works **100% standalone and local-first** with zero account, zero blockchain/DKG node, and zero cloud lock-in.

The integrations below are completely optional and designed for teams or power users who want verifiable threat provenance, shared community intelligence, or agent-level guardrails.

> **Independent project notice:** Axiom is an independent open-source project by OpenDKG contributors and is not affiliated with, endorsed by, or sponsored by Umanitek or OriginTrail.

---

## 1. ThreatBridge Thin Relay & Observatory (Open-License Threat Intel)

Axiom's ThreatShield Dashboard and `axiom check` / `axiom gateway` CLI can optionally sync a compact `~320 KB` SHA-256 verified local Bloom filter (`267,000+` open-license indicators from OpenSSF, OSV.dev, abuse.ch, OpenPhish, MetaMask Phish, CryptoScamDB, spmedia, Hagezi) plus **14 ECDSA P-256 signed Runtime Shields**:

- **Live ThreatBridge Observatory:** <https://threatbridge-thin-relay.opendkg.workers.dev/graph>
- **Open Blackbox/DKG Ruleset Feed:** <https://threatbridge-thin-relay.opendkg.workers.dev/v1/blackbox/ruleset.json>
- **Privacy-first (~0.01 ms local lookup):** 99.9% of clean lookups resolve entirely in local memory; only positive Bloom candidates are verified against `/v1/check`.
- **Quorum-protected community signals:** Live community flags require **3+ independent anonymous nodes** (or curator verification) before propagating to other Axiom instances.

See [docs/THREAT_INTELLIGENCE.md](THREAT_INTELLIGENCE.md) for the full threat intelligence lifecycle.

---

## 2. Optional Unix / Windows Complete Setup (Umanitek Agent Blackbox + OriginTrail DKG v10)

If you want to pair Axiom with **Umanitek Agent Blackbox** and a bundled **OriginTrail DKG v10** node (Oxigraph, no Docker required):

- **Windows:** Choose **Complete** inside the graphical `Axiom-Setup.exe` installer.
- **Ubuntu 24.04 / macOS:** Pass `--complete` to the installer script:

```bash
installer="$(curl -fsSL https://raw.githubusercontent.com/OpenDKG/Axiom/main/scripts/install-from-github.sh)" && bash -c "$installer" -- --complete
```

Run Complete as your desktop user with Git available. It downloads third-party dependencies, starts local services, and runs the initial Blackbox sync. Installing hooks alone does not verify blocking — review the status of each agent in Axiom and approve Codex hooks in Codex if required.
