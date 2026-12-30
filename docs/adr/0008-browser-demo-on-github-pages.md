# The public demo is a Browser demo on GitHub Pages, fed by a simulator in the visitor's browser

A visitor should be able to open one link and use FieldTrack within seconds, at no cost and with nothing that can sleep or break. The cloud demo (ADR 0006) costs credit, has a hard deadline and is destroyed after each session, so it cannot stay up. The public demo is therefore the real Angular dashboard built with a demo configuration and served from GitHub Pages. In that build, a TypeScript simulator in the browser takes the place of the API and the SignalR hub. No FieldTrack server runs anywhere, and the page makes no network call after it loads. Map tiles are off, because OpenStreetMap's tile servers would be an outside call.

## How it fits the real app

- **Same UI, different data source.** The demo configuration swaps three seams: the live hub connection (the `LIVE_HUB` token) for a simulated one, `/api/*` reads for answers from the simulator, and sign-in for a session that is always the Demo Operator. The normal build is unchanged, and CI builds and tests both.
- **Same contracts.** The simulator pushes the hub's real messages (`AssetsUpdated`, `AlertRaised`, `AlertUpdated`) with the dashboard's own types, and answers REST reads in the API's shapes.
- **Same fleet and Scenario.** It runs the repo's demo fleet (5 Assets, the Haul fleet and Power site Asset Groups, the North yard Geofence, the demo Alert Rules) and the demo Scenario's Injections on a compressed clock, from a fixed seed. Every visitor sees the same first 30 seconds: an Overheat Alert, a Geofence exit and an Offline Device. The Offline rule waits 15 s instead of 60 s, and the rule shows that value. The Overheat of Haul truck 1 stays at its peak longer than the C# simulator's, so its Alert is Active for about 75 s and a visitor has time to Acknowledge and Resolve it.
- **Operator actions only.** Acknowledge and Resolve work in memory; the Admin pages stay hidden, as they are for any Operator. Sign out is hidden too, as there is no session to leave. A reload starts over.
- **Ask FieldTrack** shows a notice and links to the recorded video and `docs/RESULTS.md`. It gives no canned answers, because a scripted reply would pass for the agent.
- **Honesty banner.** Every page says the data is simulated in the browser and links to the video, the measured results and the source. The videos are on the demo's own site and load only when opened. No simulated number is presented as a measurement.
- **One line on what to try.** Under the banner, a sentence says what the first 30 seconds bring and what to try. A visitor can hide it, and it stays hidden on every page until a reload.
- **Shared links.** After the build, `web/publish-demo.mjs` adds the link preview tags, the videos and a page for the sign-in and each Asset address, so the normal build has none of them. The preview picture is on the same site, and the page itself never requests it.
- **Phone width.** Anything that scrolls sideways at 375 px is fixed in the shared components, so the real dashboard gets the same fix; the demo build adds no layout of its own.

## Considered options

- **Replay a recording of a real stack run.** Truer to the system, since every message would come from the real ingest and rules. But it cannot react to a visitor's Acknowledge, it loops a fixed tape, and recording it needs a Docker run. Rejected.
- **Keep the cloud demo running.** Rejected: it costs credit, the credit expires (ADR 0006), and a sleeping or broken demo is worse than none.
- **A free tier host for the API (Render, Fly and the like).** Rejected: these sleep, change terms, or ask for a card. A demo running no server can do none of that.
- **OpenStreetMap tiles in the demo.** Rejected: an outside network call on every visit, and the demo should work offline once loaded. A few bundled shapes stand in for the site.

## Consequences

- The simulator's rules are a second copy of the three rule kinds (threshold with Hysteresis, Geofence exit, Offline) in TypeScript. They can drift from the C# rules, so one shared file of rule cases is run by both the C# unit tests and the simulator's tests, and CI fails if either engine disagrees. The demo never claims to be the real engine.
- Nothing in the Browser demo is a measurement. Throughput, exactly-once ingest and Alert latency are shown only by the video and `docs/RESULTS.md`.
- The demo costs nothing and needs no secret, so it can stay up indefinitely.
