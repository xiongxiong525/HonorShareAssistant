'use strict';
/*
 * Honor Share backend bridge.
 *
 * Runs inside the official Hihonornote.exe binary as an Electron "run as Node"
 * helper.  It does not create a window.  It loads Honor's own HnOfficeSdk.node
 * addon, initializes the Notepad module id, and speaks the verified HonorShare
 * IPC messages:
 *
 *   0x820032  GET allow-discover   -> callback with {"listenerstatus":0|1}
 *   0x820012  SET allow-discover   <- payload "1" (on) or "0" (off)
 *
 * stdin commands:   GET <id> | SET <id> <0|1> | SHUTDOWN <id>
 * stdout events:    @@HS@@ READY <pid>
 *                   @@HS@@ STATUS <id> <0|1>
 *                   @@HS@@ SET_DONE <id> <0|1>
 *                   @@HS@@ ERROR <id> <message>
 * Native addon logs also go to stdout and are ignored by the GUI.
 */

const fs = require('fs');
const readline = require('readline');

const ADDON_PATH = String.raw`C:\Program Files\Hihonornote\resources\app.asar.unpacked\dist\Release\HnOfficeSdk.node`;
const MODULE_HONOR_FILESHARE_SERVICE_ID = 0x1E30000;
const MODULE_OFFICE_SDK_NOTEPAD_ID = 0x1510000;
const MSG_ALLOW_DISCOVER = 0x820012;
const MSG_GET_ALLOW_DISCOVER = 0x820032;
const GET_RSP_CALLBACK = 'RegisterRecvHonorShareGetReceiveListenerStatusRspMsg';
const PREFIX = '@@HS@@ ';
const READY_DELAY_MS = 1500;
const GET_REPLY_TIMEOUT_MS = 1600;
const GET_TOTAL_TIMEOUT_MS = 4500;
const SET_TOTAL_TIMEOUT_MS = 6500;

function emit(line) {
  process.stdout.write(PREFIX + String(line).replace(/[\r\n]+/g, ' ') + '\n');
}

function errorText(err) {
  return String(err && err.message ? err.message : err || 'unknown error').replace(/\s+/g, ' ').slice(0, 500);
}

function failStartup(message) {
  emit('FATAL ' + errorText(message));
  setTimeout(function () { process.exit(1); }, 80);
}

let addon;
try {
  addon = require(ADDON_PATH);
  addon.Init('notepadUpdate');
} catch (err) {
  failStartup(typeof err === 'string' ? err : (err && err.message ? err.message : err));
  return;
}

let pending = null;
let queue = [];
let active = false;
let ready = false;
let stdoutBroken = false;
let parentClosed = false;

function clearPendingTimers(p) {
  if (!p) return;
  if (p.queryTimer) { clearTimeout(p.queryTimer); p.queryTimer = null; }
  if (p.retryTimer) { clearTimeout(p.retryTimer); p.retryTimer = null; }
}

function finishPending(line, value) {
  const p = pending;
  if (!p) return;
  clearPendingTimers(p);
  pending = null;
  if (line !== null) emit(line + ' ' + p.id + (value === undefined ? '' : ' ' + value));
  active = false;
  if (parentClosed && queue.length === 0) setTimeout(function () { process.exit(0); }, 80);
  else setImmediate(pump);
}

function failPending(p, message) {
  if (!p || pending !== p) return;
  clearPendingTimers(p);
  pending = null;
  emit('ERROR ' + p.id + ' ' + errorText(message));
  active = false;
  if (parentClosed && queue.length === 0) setTimeout(function () { process.exit(0); }, 80);
  else setImmediate(pump);
}

function onGetReply(raw) {
  if (!pending) return;
  let text = raw;
  if (text && typeof text === 'object' && typeof text.value === 'string') text = text.value;
  let value;
  try {
    const obj = typeof text === 'string' ? JSON.parse(text) : text;
    if (obj && typeof obj.listenerstatus === 'number') value = obj.listenerstatus;
  } catch (_) { return; }
  if (value !== 0 && value !== 1) return;

  const p = pending;
  if (p.qTimer) { clearTimeout(p.qTimer); p.qTimer = null; }
  if (p.kind === 'get') {
    finishPending('STATUS', value);
    return;
  }
  if (p.kind === 'set') {
    if (value === p.expected) {
      finishPending('SET_DONE', value);
    } else if (Date.now() < p.deadline) {
      p.retryTimer = setTimeout(function () {
        p.retryTimer = null;
        if (pending === p) sendGetQuery(p);
      }, 220);
    } else {
      failPending(p, 'switch did not reach requested state');
    }
  }
}

let registered = false;
try {
  addon[GET_RSP_CALLBACK](function () { onGetReply(arguments[0]); });
  registered = typeof addon.SendIPCMsgWithFromModuleId === 'function';
} catch (err) {
  failStartup(err);
  return;
}
if (!registered) {
  failStartup('HnOfficeSdk.node is missing required functions');
  return;
}

function sendGetQuery(p) {
  if (pending !== p) return;
  try {
    addon.SendIPCMsgWithFromModuleId(MODULE_HONOR_FILESHARE_SERVICE_ID, MSG_GET_ALLOW_DISCOVER, MODULE_OFFICE_SDK_NOTEPAD_ID, '');
  } catch (err) {
    failPending(p, err);
    return;
  }
  p.qTimer = setTimeout(function () {
    p.qTimer = null;
    if (pending !== p) return;
    if (p.kind === 'get') {
      failPending(p, 'timeout waiting for honor share status response');
    } else if (Date.now() < p.deadline) {
      sendGetQuery(p);
    } else {
      failPending(p, 'timeout waiting for switch confirmation');
    }
  }, GET_REPLY_TIMEOUT_MS);
}

function startGet(id) {
  const p = { id: id, kind: 'get', deadline: Date.now() + GET_TOTAL_TIMEOUT_MS };
  pending = p;
  sendGetQuery(p);
}

function startSet(id, value) {
  const p = { id: id, kind: 'set', expected: value, deadline: Date.now() + SET_TOTAL_TIMEOUT_MS };
  pending = p;
  try {
    addon.SendIPCMsgWithFromModuleId(MODULE_HONOR_FILESHARE_SERVICE_ID, MSG_ALLOW_DISCOVER, MODULE_OFFICE_SDK_NOTEPAD_ID, value === 1 ? '1' : '0');
  } catch (err) {
    failPending(p, err);
    return;
  }
  // Fire-and-forget write: confirm by polling the verified read-only query.
  setTimeout(function () {
    if (pending === p) sendGetQuery(p);
  }, 220);
}

function pump() {
  if (active || !ready) return;
  if (queue.length === 0) {
    if (parentClosed) process.exit(0);
    return;
  }
  active = true;
  const parts = queue.shift();
  const cmd = parts[0];
  const id = parseInt(parts[1], 10);

  if (cmd === 'GET') {
    startGet(id);
  } else if (cmd === 'SET') {
    const value = parseInt(parts[2], 10);
    if (value !== 0 && value !== 1) {
      emit('ERROR ' + id + ' bad SET value');
      active = false;
      setImmediate(pump);
      return;
    }
    startSet(id, value);
  } else if (cmd === 'SHUTDOWN') {
    emit('BYE ' + id);
    active = false;
    setTimeout(function () { process.exit(0); }, 80);
  } else {
    emit('ERROR ' + id + ' unknown command');
    active = false;
    setImmediate(pump);
  }
}

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', function (line) {
  const t = String(line).trim();
  if (!t) return;
  const parts = t.split(/\s+/);
  if (!ready) {
    queue.push(parts);
    return;
  }
  queue.push(parts);
  pump();
});
rl.on('close', function () {
  // Parent closed stdin. Let an in-flight GET/SET finish so piped tests work;
  // the GUI uses SHUTDOWN or kills this exact child process when it exits.
  parentClosed = true;
  if (!pending && !active && queue.length === 0) process.exit(0);
});
process.stdout.on('error', function () { stdoutBroken = true; });

// The addon connects its named pipe asynchronously after Init (measured < 1s).
setTimeout(function () {
  if (!ready) {
    ready = true;
    emit('READY ' + process.pid);
    pump();
  }
}, READY_DELAY_MS);

setInterval(function () {}, 1000);
