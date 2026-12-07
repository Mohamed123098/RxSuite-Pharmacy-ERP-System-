// Puts the API's real answers into the Postman collection as saved examples.
//
// CI runs the whole collection, in order, against the API on a fresh SQL Server database (so the Ids in
// the examples line up), then this script pairs each request with what the API actually answered:
//   - a 2xx answer replaces the generated sample: the example is real data;
//   - a 4xx answer is added next to the generated sample, showing the real error format.
// Secrets in answers (tokens, client and signing secrets) are masked.
//
// Two runs give fuller examples: the first creates the data, the second finds the lists full. For each
// request the best answer is kept: a success over an error, and the later success over an earlier one
// (except a create that already succeeded, whose repeat only conflicts).
//
// Usage: node scripts/ci/postman-examples.js <collection.json> <output.json> <newman-run1.json> [<newman-run2.json> ...]

const fs = require('fs');
const [collectionPath, outputPath, ...runPaths] = process.argv.slice(2);
const collection = JSON.parse(fs.readFileSync(collectionPath, 'utf8'));
const runs = runPaths.map(p => JSON.parse(fs.readFileSync(p, 'utf8')).run.executions);
const ok = r => r && r.response && r.response.code >= 200 && r.response.code < 300;

const SECRET = /^(accessToken|refreshToken|access_token|clientSecret|signingSecret|secret|password|pin)$/i;
const STATUS = { 200: 'OK', 201: 'Created', 204: 'No Content', 400: 'Bad Request', 401: 'Unauthorized', 403: 'Forbidden', 404: 'Not Found', 409: 'Conflict', 429: 'Too Many Requests' };

function mask(value) {
  if (Array.isArray(value)) return value.map(mask);
  if (value && typeof value === 'object') {
    const out = {};
    for (const [k, v] of Object.entries(value)) out[k] = SECRET.test(k) && typeof v === 'string' ? '<hidden>' : mask(v);
    return out;
  }
  return value;
}

// Newman runs requests depth-first in collection order, once each: the n-th request is the n-th run.
const requests = [];
(function walk(items) {
  for (const item of items) item.item ? walk(item.item) : requests.push(item);
})(collection.item);

let real = 0, errors = 0, skipped = 0;
requests.forEach((item, i) => {
  const candidates = runs.map(executions => executions[i]).filter(r => r && r.item.name === item.name && r.response);
  const successes = candidates.filter(ok);
  const run = successes.length ? successes[successes.length - 1] : candidates[candidates.length - 1];
  if (!run || run.item.name !== item.name || !run.response) { skipped++; return; }
  const code = run.response.code;
  const headers = run.response.header || [];
  const contentType = (headers.find(h => h.key.toLowerCase() === 'content-type') || {}).value || '';
  const raw = run.response.stream ? Buffer.from(run.response.stream.data) : Buffer.alloc(0);

  let body = '', language = 'text';
  if (contentType.includes('json')) {
    try { body = JSON.stringify(mask(JSON.parse(raw.toString('utf8'))), null, 2); language = 'json'; }
    catch { body = raw.toString('utf8'); }
  } else if (raw.length > 0) {
    const name = (headers.find(h => h.key.toLowerCase() === 'content-disposition') || {}).value || '';
    body = `(a file: ${contentType}, ${raw.length} bytes) ${name}`.trim();
  }

  const example = {
    name: `${code} ${STATUS[code] || ''} — real answer`.replace('  ', ' '),
    originalRequest: JSON.parse(JSON.stringify(item.request)),
    status: run.response.status || STATUS[code] || '',
    code,
    _postman_previewlanguage: language,
    header: [{ key: 'Content-Type', value: contentType || 'text/plain' }],
    body
  };

  const generated = (item.response || []).filter(r => !String(r.name).includes('real answer'));
  if (code >= 200 && code < 300) { item.response = [example]; real++; }
  else { item.response = [...generated, example]; errors++; }
});

collection.info.name = 'RxSuite API (with real answers)';
collection.info.description = `**The examples in this copy are the API's real answers**, recorded by CI on a fresh database by running every request in order, twice (secrets hidden). A request whose run did not succeed there (a missing permission, a record the run did not create) keeps its generated sample and shows the real error next to it.\n\n` + collection.info.description;
fs.writeFileSync(outputPath, JSON.stringify(collection, null, 2) + '\n');
console.log(`real 2xx answers: ${real}, real error answers: ${errors}, not run: ${skipped}, of ${requests.length} requests`);
