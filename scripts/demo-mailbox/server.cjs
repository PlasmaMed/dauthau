const { SMTPServer } = require('smtp-server');
const { simpleParser } = require('mailparser');
const { createServer } = require('node:http');
const { mkdirSync, readdirSync, statSync, readFileSync, writeFile } = require('node:fs');
const { join } = require('node:path');
const { randomUUID } = require('node:crypto');

const directory = process.argv[2];
const maxBytes = 2 * 1024 * 1024;
mkdirSync(directory, { recursive: true });

const smtp = new SMTPServer({
  authOptional: true,
  disabledCommands: ['STARTTLS', 'AUTH'],
  disableReverseLookup: true,
  size: maxBytes,
  onData(stream, session, done) {
    const chunks = [];
    let size = 0;
    stream.on('data', chunk => {
      size += chunk.length;
      if (size <= maxBytes) chunks.push(chunk);
    });
    stream.on('error', done);
    stream.on('end', () => {
      if (size > maxBytes) {
        const error = new Error('Message exceeds the demo mailbox limit');
        error.responseCode = 552;
        done(error);
        return;
      }
      const file = join(directory, Date.now() + '-' + randomUUID() + '.eml');
      writeFile(file, Buffer.concat(chunks), { flag: 'wx' }, done);
    });
  },
});

const messageName = /^[0-9]{13}-[0-9a-f-]{36}\.eml$/;
const date = new Intl.DateTimeFormat('vi-VN', { dateStyle: 'short', timeStyle: 'medium', timeZone: 'Asia/Ho_Chi_Minh' });
const http = createServer(async (request, response) => {
  response.setHeader('X-Content-Type-Options', 'nosniff');
  response.setHeader('Cache-Control', 'no-store');
  if (request.method !== 'GET') {
    response.writeHead(405, { Allow: 'GET' }).end();
    return;
  }
  try {
    const url = new URL(request.url, 'http://127.0.0.1');
    const path = url.pathname;
    if (path === '/') {
      const names = readdirSync(directory).filter(name => messageName.test(name)).sort().reverse();
      const messages = names.map(name => '<li><a href="/message/' + name + '?format=html">Email nhận lúc ' +
        date.format(statSync(join(directory, name)).mtime) + '</a></li>').join('');
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end('<!doctype html><html lang="vi"><meta charset="utf-8"><meta name="viewport" content="width=device-width">' +
        '<title>Hộp thư thử đấu thầu</title><style>body{max-width:42rem;margin:3rem auto;padding:0 1rem;font:16px system-ui;color:#17243b}' +
        'li{padding:.5rem}a{color:#2457ce}</style><main><h1>Hộp thư thử đấu thầu</h1>' +
        (messages ? '<ul>' + messages + '</ul>' : '<p>Chưa nhận được email.</p>') + '</main>');
      return;
    }
    const name = path.startsWith('/message/') ? path.slice('/message/'.length) : '';
    if (!messageName.test(name)) { response.writeHead(404).end(); return; }
    const raw = readFileSync(join(directory, name));
    if (url.searchParams.get('format') === 'eml') {
      response.writeHead(200, { 'Content-Type': 'message/rfc822', 'Content-Disposition': 'attachment; filename="dauthau-demo.eml"' }).end(raw);
      return;
    }
    const message = await simpleParser(raw, { skipTextToHtml: true });
    if (url.searchParams.get('format') === 'html' && message.html) {
      response.setHeader('Content-Security-Policy', "sandbox; default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'");
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' }).end(message.html);
    } else {
      response.writeHead(200, { 'Content-Type': 'text/plain; charset=utf-8' }).end(message.text ?? '');
    }
  } catch (error) {
    if (error.code === 'ENOENT') { response.writeHead(404).end(); return; }
    console.error(error);
    response.writeHead(500).end();
  }
});

smtp.on('error', error => { console.error(error); process.exit(1); });
http.on('error', error => { console.error(error); process.exit(1); });
smtp.listen(51025, '127.0.0.1');
http.listen(8025, '127.0.0.1');

