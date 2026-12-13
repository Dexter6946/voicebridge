import { randomBytes, timingSafeEqual } from 'node:crypto';
import { mkdir, readFile, rename, rm, stat, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { homedir } from 'node:os';
import { isAbsolute, join, resolve } from 'node:path';

export const name = 'voicebridge-dsh-desktop';
export const inject = ['sessionController', 'workspaceRegistry'];

const sessionID = /^[A-Za-z0-9][A-Za-z0-9:_-]{0,159}$/;
const uuid = /^[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}$/;
const maxBody = 65536;

function send(response, status, body) {
  if (response.destroyed || response.writableEnded) return;
  response.writeHead(status, {'Content-Type': 'application/json', 'Cache-Control': 'no-store'});
  response.end(JSON.stringify(body));
}

async function readBody(request) {
  if (request.headers['content-type'] !== 'application/json') return undefined;
  const chunks = [];
  let length = 0;
  for await (const chunk of request) {
    length += chunk.length;
    if (length > maxBody) return undefined;
    chunks.push(chunk);
  }
  try {
    const value = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    return value !== null && typeof value === 'object' && !Array.isArray(value) ? value : undefined;
  } catch {
    return undefined;
  }
}

function normalized(path) {
  const absolute = resolve(path);
  return process.platform === 'win32' ? absolute.toLowerCase() : absolute;
}

async function sessions(controller, registry, signal) {
  const {items} = await controller.list({}, signal);
  if (!Array.isArray(items) || items.length > 32768) throw new Error('unavailable session list');
  const archived = new Set(registry.archivedSessionIds);
  return items.filter(row => typeof row.sessionId === 'string' && sessionID.test(row.sessionId)
    && row.origin !== 'subagent' && !archived.has(row.sessionId));
}

async function selectedStatus(controller, row, signal) {
  let fallback = row.running === true ? 'running' : 'idle';
  if (row.formatStatus === 'migration-required' || row.formatStatus === 'unreadable') return fallback;
  try {
    const state = await controller.state({sessionId: row.sessionId}, signal);
    if (Array.isArray(state.pendingInput) && state.pendingInput.length > 0) return 'waiting';
    if (state.running === true) return 'running';
    if (state.running !== false) return fallback;
    fallback = 'idle';
    if (row.blank === true || (Array.isArray(state.queue) && state.queue.length > 0)
      || !Number.isSafeInteger(state.cursor) || state.cursor < 0) return 'idle';
    const page = await controller.events({address: {kind: 'session', sessionId: row.sessionId},
      throughSeq: state.cursor, maxMessages: 1}, signal);
    if (!Array.isArray(page.records) || page.cursor !== state.cursor) return 'idle';
    for (let i = page.records.length - 1; i >= 0; i--) {
      const event = page.records[i]?.event;
      if (event?.type === 'turn/start') return 'idle';
      if (event?.type !== 'turn/end') continue;
      const reason = event.data?.reason?.kind;
      if (reason === 'completed') return 'completed';
      if (reason === 'aborted' || reason === 'interrupted') return 'interrupted';
      if (reason === 'error') return 'failed';
      return 'idle';
    }
    return 'idle';
  } catch {
    // A passive status read must not block listing or be interpreted as completion.
    return fallback;
  }
}

function appLocalDir() {
  if (process.platform === 'win32') {
    const local = process.env.LOCALAPPDATA;
    return local && isAbsolute(local) ? local : join(homedir(), 'AppData', 'Local');
  }
  if (process.platform === 'darwin') return join(homedir(), 'Library', 'Caches');
  const cache = process.env.XDG_CACHE_HOME;
  return cache && isAbsolute(cache) ? cache : join(homedir(), '.cache');
}

export async function apply(ctx) {
  const base = appLocalDir();
  const directory = join(base, 'VibeVoidge', 'DSHDesktop');
  const endpointFile = join(directory, 'endpoint.json');
  const token = randomBytes(32).toString('hex');
  const expected = Buffer.from(`Bearer ${token}`);
  const controller = ctx.sessionController;
  const registry = ctx.workspaceRegistry;
  let disposed = false;
  let published = false;

  async function handle(request, response) {
    const header = Buffer.from(request.headers.authorization ?? '');
    if (request.socket.remoteAddress !== '127.0.0.1' || request.headers.origin !== undefined
      || request.headers.host !== `127.0.0.1:${server.address()?.port}`
      || header.length !== expected.length || !timingSafeEqual(header, expected)) {
      send(response, 401, {code: 'unauthorized'});
      return;
    }
    const signal = AbortSignal.timeout(9000);
    const sessionList = '/v1/sessions';
    if (request.method === 'GET' && (request.url === sessionList || request.url?.startsWith(`${sessionList}?`))) {
      let selected;
      if (request.url !== sessionList) {
        const query = new URLSearchParams(request.url.slice(sessionList.length + 1));
        selected = query.get('selected');
        if (query.size !== 1 || selected === null || !sessionID.test(selected)) {
          send(response, 400, {code: 'invalid_request'});
          return;
        }
      }
      const rows = await sessions(controller, registry, signal);
      const target = rows.find(row => row.sessionId === selected);
      const status = target ? await selectedStatus(controller, target,
        AbortSignal.any([signal, AbortSignal.timeout(1500)])) : undefined;
      send(response, 200, {sessions: rows.map(row => ({
        id: row.sessionId,
        title: typeof row.projections?.values?.title === 'string' ? row.projections.values.title.slice(0, 480) : '',
        cwd: typeof row.cwd === 'string' ? row.cwd : '',
        updatedAt: Number.isSafeInteger(row.updatedAt) && row.updatedAt >= 0 ? row.updatedAt : 0,
        status: row === target ? status : row.running === true ? 'running' : 'idle',
        canSend: row.formatStatus !== 'migration-required' && row.formatStatus !== 'unreadable',
      }))});
      return;
    }
    if (request.method !== 'POST' || (request.url !== '/v1/prompt' && request.url !== '/v1/new')) {
      send(response, 404, {code: 'route_unavailable'});
      return;
    }
    const body = await readBody(request);
    if (!body || typeof body.requestId !== 'string' || !uuid.test(body.requestId)) {
      send(response, 400, {code: 'invalid_request'});
      return;
    }
    if (request.url === '/v1/new') {
      if (typeof body.cwd !== 'string' || !isAbsolute(body.cwd)) {
        send(response, 400, {code: 'invalid_workspace'});
        return;
      }
      const rows = await sessions(controller, registry, signal);
      const scratch = join(base, 'VoiceBridge', 'NewChats', 'workspaces', body.requestId);
      const cwd = normalized(body.cwd);
      if (cwd !== normalized(scratch) && !rows.some(row => typeof row.cwd === 'string' && isAbsolute(row.cwd) && normalized(row.cwd) === cwd)) {
        send(response, 400, {code: 'invalid_workspace'});
        return;
      }
      if (!(await stat(body.cwd)).isDirectory()) {
        send(response, 400, {code: 'invalid_workspace'});
        return;
      }
      signal.throwIfAborted();
      const created = await controller.create({cwd: body.cwd, sessionId: body.requestId});
      if (typeof created.sessionId !== 'string' || !sessionID.test(created.sessionId)) {
        send(response, 502, {code: 'unconfirmed'});
        return;
      }
      send(response, 200, {id: created.sessionId});
      return;
    }
    if (typeof body.id !== 'string' || !sessionID.test(body.id) || typeof body.text !== 'string'
      || body.text.length > 8000 || !body.text.trim()) {
      send(response, 400, {code: 'invalid_request'});
      return;
    }
    const row = (await sessions(controller, registry, signal)).find(item => item.sessionId === body.id);
    if (!row) {
      send(response, 404, {code: 'session_unavailable'});
      return;
    }
    if (row.formatStatus === 'migration-required' || row.formatStatus === 'unreadable') {
      send(response, 409, {code: 'session_needs_desktop'});
      return;
    }
    if (row.agentAvailable) {
      const active = await controller.state({sessionId: body.id}, signal);
      if (active.pendingInput.length > 0) {
        send(response, 409, {code: 'session_waiting'});
        return;
      }
    }
    if (registry.archivedSessionIds.includes(body.id)) {
      send(response, 404, {code: 'session_unavailable'});
      return;
    }
    const ack = await controller.prompt({sessionId: body.id, requestId: body.requestId,
      mode: 'queue', content: [{type: 'text', text: body.text}]}, signal);
    if (ack.accepted !== true) {
      send(response, 502, {code: 'unconfirmed'});
      return;
    }
    send(response, 200, {id: body.id, accepted: true});
  }

  const server = createServer({requestTimeout: 11000, headersTimeout: 8000, maxHeaderSize: 8192}, (request, response) => {
    void handle(request, response).catch(() => send(response, 502, {code: 'unconfirmed'}));
  });
  server.maxConnections = 12;
  server.keepAliveTimeout = 1000;
  server.on('error', () => ctx.logger?.warn?.('VoiceBridge loopback listener unavailable'));
  ctx.on('dispose', async () => {
    disposed = true;
    server.close();
    server.closeAllConnections();
    if (!published) return;
    try {
      if (JSON.parse(await readFile(endpointFile, 'utf8')).token === token) await rm(endpointFile);
    } catch {
      // A stopped or superseded listener must not delete another process's discovery record.
    }
  });

  try {
    await mkdir(directory, {recursive: true, mode: 0o700});
    if (disposed) return;
    await new Promise((ok, fail) => {
      server.once('error', fail);
      server.listen(0, '127.0.0.1', () => {
        server.removeListener('error', fail);
        ok();
      });
    });
    if (disposed) {
      server.close();
      return;
    }
    const temp = join(directory, `endpoint-${process.pid}-${randomBytes(8).toString('hex')}.tmp`);
    try {
      await writeFile(temp, JSON.stringify({version: 1, port: server.address().port, pid: process.pid, token}),
        {flag: 'wx', mode: 0o600});
      if (!disposed) {
        await rename(temp, endpointFile);
        published = true;
      }
    } finally {
      await rm(temp, {force: true});
    }
  } catch {
    server.close();
    ctx.logger?.warn?.('VoiceBridge could not publish the local DeepSeek Harness endpoint');
  }
}
