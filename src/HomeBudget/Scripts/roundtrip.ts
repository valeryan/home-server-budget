/** Times calls from this browser to the server and back over the live connection. */
export async function measure(server: DotNetObject, samples: number): Promise<number[]> {
  const timings: number[] = []
  for (let i = 0; i < samples; i++) {
    const start = performance.now()
    await server.invokeMethodAsync<void>('Echo')
    timings.push(performance.now() - start)
  }
  return timings
}
