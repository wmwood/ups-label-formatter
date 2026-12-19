import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const web = fileURLToPath(new URL('../../src/Web/dist/web/browser/', import.meta.url));
const dll = fileURLToPath(
  new URL('../../src/Server/bin/Release/net10.0/Server.dll', import.meta.url),
);

export async function startHost(port = 0) {
  const child = spawn('dotnet', [dll, '--urls', 'http://127.0.0.1:' + port, '--webroot', web], {
    cwd: root,
    env: {
      ...process.env,
      'Logging__LogLevel__Microsoft.Hosting.Lifetime': 'Information',
    },
    stdio: ['ignore', 'pipe', 'pipe'],
    windowsHide: true,
  });
  child.stderr.resume();

  async function stop() {
    if (child.exitCode !== null || child.signalCode !== null || !child.pid) return;
    const exited = once(child, 'exit');
    child.kill();
    await exited;
  }

  let logs = '';
  let timer;
  try {
    const url = await new Promise((resolve, reject) => {
      const failed = () => reject(new Error('The browser test host stopped before listening.'));
      child.once('error', failed);
      child.once('exit', failed);
      child.stdout.on('data', (chunk) => {
        logs = (logs + chunk.toString()).slice(-4096);
        const listening = logs.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)\s/);
        if (listening) resolve(listening[1]);
      });
      timer = setTimeout(
        () => reject(new Error('The browser test host did not start in time.')),
        20_000,
      );
    });
    return { url, stop };
  } catch (error) {
    await stop();
    throw error;
  } finally {
    clearTimeout(timer);
  }
}
