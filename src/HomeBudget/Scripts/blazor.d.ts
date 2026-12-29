/** The parts of Blazor's browser API that this app uses. */
interface BlazorApi {
  /** False means the server answered but no longer has the circuit. Throws when the server is unreachable. */
  reconnect(): Promise<boolean>
  resumeCircuit(): Promise<boolean>
}

type ReconnectState = 'show' | 'hide' | 'retrying' | 'failed' | 'rejected' | 'paused' | 'resume-failed'

declare const Blazor: BlazorApi

/** A .NET object handed to the browser through JS interop. */
interface DotNetObject {
  invokeMethodAsync<T>(method: string, ...args: unknown[]): Promise<T>
}
