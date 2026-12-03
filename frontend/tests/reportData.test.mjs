import test from 'node:test';
import assert from 'node:assert/strict';
import { loadReportData, loadReportHistorySummary } from '../src/lib/reportData.ts';

const older = { session_id: 'older', session_code: 'S-099', created_at: '2026-10-23T12:34:41Z' };
const latest = { session_id: 'latest', session_code: 'S-101', created_at: '2026-10-23T13:37:51Z' };
const summary = { server_time: '2026-10-23T13:40:00Z', totals: { total_sessions: 2, this_month_count: 2, escalated_count: 0 }, recurring_issues_count: 0, warning_signs_active_count: 0 };
const response = (data, ok = true) => ({ ok, json: async () => data });
const controller = () => new AbortController();

test('checks and optional history totals use separate uncached requests', async () => {
  const calls = [];
  const abort = controller();
  const fetchReport = async (path, options) => {
    calls.push({ path, options });
    return response(path.includes('/sessions') ? { sessions: [older, latest] } : summary);
  };
  const result = await loadReportData(fetchReport, abort.signal);
  assert.deepEqual(calls.map(call => call.path), ['/api/diagnosis/sessions']);
  const totals = await loadReportHistorySummary(fetchReport, result.sessions.length, abort.signal);
  assert.deepEqual(calls.map(call => call.path), ['/api/diagnosis/sessions', '/api/dashboard/summary']);
  for (const { options } of calls) {
    assert.equal(options.signal, abort.signal);
    assert.equal(options.cache, 'no-store');
  }
  assert.deepEqual(result.sessions, [latest, older]);
  assert.equal(totals.totals.total_sessions, 2);
  assert.equal(totals.server_time, summary.server_time);
});

test('array and object session responses are supported, including a verified empty history', async () => {
  for (const data of [[older], { sessions: [older] }, []]) {
    const rows = Array.isArray(data) ? data : data.sessions;
    const result = await loadReportData(async () => response(data), controller().signal);
    assert.equal(result.sessions.length, rows.length);
  }
});

test('a failed checks request cannot publish a summary-only refresh', async () => {
  const calls = [];
  await assert.rejects(loadReportData(async path => { calls.push(path); return response(null, false); }, controller().signal), /checks could not be loaded/);
  assert.equal(calls.length, 1);
});

test('a failed optional summary leaves the verified saved checks available', async () => {
  const fetchReport = async path => path.includes('/sessions') ? response([latest]) : response(null, false);
  const { sessions } = await loadReportData(fetchReport, controller().signal);
  await assert.rejects(loadReportHistorySummary(fetchReport, sessions.length, controller().signal), /summary could not be loaded/);
  assert.deepEqual(sessions, [latest]);
});

test('malformed checks are errors, not an invented empty history', async () => {
  for (const data of [null, {}, { sessions: null }, [null], [{}], [{ session_id: '' }], [{ ...latest, proof: {} }]]) {
    await assert.rejects(loadReportData(async () => response(data), controller().signal), /checks could not be verified/);
  }
});

test('invalid or missing totals and timestamps cannot become a healthy zero-count report', async () => {
  for (const data of [null, {}, { ...summary, totals: {} }, { ...summary, server_time: 'invalid' },
    { ...summary, recurring_issues_count: -1 }, { ...summary, warning_signs_active_count: null },
    { ...summary, totals: { ...summary.totals, total_sessions: '2' } },
    { ...summary, totals: { ...summary.totals, this_month_count: NaN } },
    { ...summary, totals: { ...summary.totals, escalated_count: 0.5 } }]) {
    await assert.rejects(loadReportHistorySummary(async () => response(data), 1, controller().signal), /summary could not be verified/);
  }
});

test('a summary with fewer total records than the loaded list is rejected, not silently mixed', async () => {
  await assert.rejects(loadReportHistorySummary(async () => response({ ...summary, totals: { ...summary.totals, total_sessions: 1 } }), 2, controller().signal), /summary could not be verified/);
});

test('network and JSON failures reject the affected request', async () => {
  const offline = async () => { throw new Error('offline'); };
  await assert.rejects(loadReportData(offline, controller().signal), /offline/);
  await assert.rejects(loadReportHistorySummary(offline, 1, controller().signal), /offline/);
  await assert.rejects(loadReportData(async () => ({ ok: true, json: async () => { throw new SyntaxError('invalid JSON'); } }), controller().signal), SyntaxError);
});

test('an already canceled request never fetches and cancellation discards a completed response', async () => {
  const abort = controller();
  abort.abort();
  await assert.rejects(loadReportData(async () => { assert.fail('No request should be sent'); }, abort.signal), { name: 'AbortError' });
  await assert.rejects(loadReportHistorySummary(async () => { assert.fail('No request should be sent'); }, 0, abort.signal), { name: 'AbortError' });
  const between = controller();
  let calls = 0;
  await assert.rejects(loadReportData(async () => {
    calls++;
    between.abort();
    return response([latest]);
  }, between.signal), { name: 'AbortError' });
  assert.equal(calls, 1);
});

test('a late canceled result cannot replace a newer successful refresh', async () => {
  const old = controller();
  let release;
  const pending = loadReportHistorySummary(async () => {
    await new Promise(resolve => { release = resolve; });
    return response(summary);
  }, 1, old.signal);
  await new Promise(resolve => setImmediate(resolve));
  old.abort();
  const fresh = await loadReportData(async () => response([latest]), controller().signal);
  release();
  await assert.rejects(pending, { name: 'AbortError' });
  assert.equal(fresh.sessions[0].session_id, latest.session_id);
});
