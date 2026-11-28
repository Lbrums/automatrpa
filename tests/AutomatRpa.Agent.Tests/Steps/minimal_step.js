// A minimal step in another language, without any SDK (CA-004.2): JavaScript on Node.js, standard library only.
// It speaks the step contract by hand (ADR-007 Part 2, DEC-89), with the modes the conformance suite uses.
// Test fixture: the token it prints is fake.
'use strict';

const fs = require('node:fs');
const path = require('node:path');
const readline = require('node:readline');

const lines = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
let start = null;
let marker = '';
let onCancel = () => {};

function send(message) {
  process.stdout.write(marker + ' ' + JSON.stringify(message) + '\n');
}

function end(code) {
  // Exit once what was written has reached the pipe; stdin keeps the event loop alive otherwise.
  process.stderr.write('', () => process.stdout.write('', () => process.exit(code)));
}

lines.on('line', (line) => {
  if (start === null) {
    start = JSON.parse(line);
    marker = start.marker;
    run();
    return;
  }
  if (JSON.parse(line).type === 'cancel') {
    onCancel();
  }
});
// stdin closed: stop now.
lines.on('close', () => onCancel());

function run() {
  const inputs = start.inputs || {};
  const mode = inputs.mode || 'echo';
  const token = ((start.credentials || {}).auth || {}).token || '';
  send({ type: 'hello', protocol_version: 1, sdk: { name: 'none', version: '0' } });

  switch (mode) {
    case 'echo':
      send({ type: 'log', level: 'info', message: 'token is ' + token, fields: { attempt: start.context.attempt_number } });
      send({ type: 'progress', fraction: 0.5, message: 'half' });
      send({ type: 'heartbeat' });
      process.stdout.write('a plain stdout line\n');
      process.stderr.write('a stderr line with ' + token + '\n');
      fs.writeFileSync(path.join(start.context.work_dir, 'scratch.txt'), 'left by the step', 'utf8');
      send({ type: 'result', outputs: { echo: inputs.value, work_dir_known: Boolean(start.context.work_dir), leak: token } });
      return end(0);
    case 'error_transient':
      send({ type: 'error', category: 'transient', message: 'the fake service said try later' });
      return end(0);
    case 'error_permanent':
      send({ type: 'error', category: 'permanent', message: 'the fake service refused the input' });
      return end(0);
    case 'error_secret':
      send({ type: 'error', category: 'permanent', message: 'login refused for ' + token });
      return end(0);
    case 'crash':
      return end(3);
    case 'slow': {
      // Heartbeats by hand while it works (CA-004.5).
      const deadline = Date.now() + Number(inputs.seconds || 2) * 1000;
      const beat = setInterval(() => {
        if (Date.now() < deadline) {
          send({ type: 'heartbeat' });
          return;
        }
        clearInterval(beat);
        send({ type: 'result', outputs: { done: true } });
        end(0);
      }, 100);
      return undefined;
    }
    case 'busy':
    case 'graceful':
      // Heartbeats until cancelled; graceful exits on cancel, busy ignores it.
      send({ type: 'log', level: 'info', message: 'running ' + mode });
      setInterval(() => send({ type: 'heartbeat' }), 100);
      if (mode === 'graceful') {
        onCancel = () => end(0);
      }
      return undefined;
    default:
      return end(2);
  }
}
