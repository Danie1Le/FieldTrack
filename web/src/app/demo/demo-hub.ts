import { LiveHubConnection } from '../control-room/live-fleet';
import { BrowserSimulator, Push } from './browser-simulator';

/**
 * The live hub connection of the Browser demo (the `LIVE_HUB` seam, ADR 0008): while started it runs the simulator once
 * a second and hands its pushes to the handlers, as SignalR hands the API hub's. It never drops, so the reconnect
 * handlers are never called.
 */
export class DemoHub implements LiveHubConnection {
  private readonly handlers = new Map<string, (payload: never) => void>();
  private timer?: ReturnType<typeof setInterval>;

  constructor(private readonly simulator: BrowserSimulator) {}

  on(event: string, handler: (payload: never) => void): void {
    this.handlers.set(event, handler);
  }

  onreconnecting(): void {}
  onreconnected(): void {}
  onclose(): void {}

  async start(): Promise<void> {
    this.run();
    this.timer = setInterval(() => this.run(), 1000);
  }

  async stop(): Promise<void> {
    clearInterval(this.timer);
  }

  private run(): void {
    this.simulator.advanceTo(Date.now()).forEach((push: Push) => this.handlers.get(push.event)?.(push.payload as never));
  }
}
