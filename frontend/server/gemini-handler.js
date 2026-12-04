import { applyCloudHeaders, boundedJson, cloudConfig } from './cloud-config.js';
import { MODEL_ROUTES, REQUEST_BYTES } from './gemini-policy.js';
import { diagnosticResponse, prepareDiagnosticRequest, verifyReplay } from './gemini-diagnostics.js';
import { randomUUID } from 'node:crypto';

export const CLOUD_TIMEOUT_MS = Object.freeze({ identity: 4000, quota: 4000, provider: 32000 });

// Dependencies are explicit so access-control tests never consume a live API quota.
export function createGeminiHandler({ env = process.env, fetchImpl = globalThis.fetch,
  timeoutSignal = milliseconds => AbortSignal.timeout(milliseconds), logger = console } = {}) {
  return async function handler(req, res) {
    const requestId = randomUUID();
    let stage = 'request';
    let started = performance.now();
    const finishTiming = () => {
      if (stage !== 'request') res.setHeader('X-RigMD-' + stage + '-ms', String(Math.round(performance.now() - started)));
      res.setHeader('X-RigMD-Stage', stage);
    };
    const enter = next => {
      finishTiming();
      stage = next;
      started = performance.now();
    };
    res.setHeader('X-RigMD-Request-Id', requestId);
    const fail = (status, error, code = 'service-unavailable') => {
      logger.info?.('Cloud AI request failed.', { requestId, stage, status, code });
      finishTiming();
      return res.status(status).json({ error, code, fallbackToLocal: true });
    };
    if (!applyCloudHeaders(req, res, env)) return fail(403, 'Origin not permitted.');
    if (req.method === 'OPTIONS') return res.status(204).end();
    if (req.method !== 'POST') { res.setHeader('Allow', 'POST, OPTIONS'); return fail(405, 'Method not permitted.'); }
    const authorization = req.headers?.authorization;
    if (typeof authorization !== 'string' || authorization.length > 8192 ||
      !/^Bearer [A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$/.test(authorization))
      return fail(401, 'Sign in to RigMD to use cloud AI.');
    const config = cloudConfig(env);
    const serviceKey = env.SUPABASE_SECRET_KEY || env.SUPABASE_SERVICE_ROLE_KEY;
    if (!config || !serviceKey || !env.GEMINI_API_KEY) return fail(503, 'Cloud AI is unavailable.');
    if (typeof req.headers?.['content-type'] !== 'string' ||
      req.headers['content-type'].split(';')[0].trim().toLowerCase() !== 'application/json')
      return fail(415, 'A JSON request is required.');
    let payload;
    try {
      if (Number(req.headers?.['content-length']) > REQUEST_BYTES) return fail(413, 'Request is too large.');
      const serialized = typeof req.body === 'string' ? req.body : JSON.stringify(req.body);
      if (!serialized) return fail(400, 'Invalid request.');
      if (Buffer.byteLength(serialized, 'utf8') > REQUEST_BYTES) return fail(413, 'Request is too large.');
      payload = JSON.parse(serialized);
    } catch { return fail(400, 'Invalid JSON request.'); }
    const model = req.query?.model ?? 'gemini-3.5-flash';
    const providerModel = MODEL_ROUTES.get(model);
    if (!providerModel) return fail(400, 'Model not permitted.', 'model-unavailable');
    const prepared = prepareDiagnosticRequest(payload, model);
    if (!prepared) return fail(400, 'Request content is not permitted. Update RigMD if needed.', 'invalid-request');
    enter('identity');
    try {
      const userResponse = await fetchImpl(`${config.projectUrl}/auth/v1/user`, {
        headers: { apikey: config.publicKey, Authorization: authorization }, signal: timeoutSignal(CLOUD_TIMEOUT_MS.identity), redirect: 'error',
      });
      if (!userResponse.ok) {
        await userResponse.body?.cancel();
        if (userResponse.status === 429) { res.setHeader('Retry-After', '60'); return fail(429, 'Cloud sign-in is busy. Try again later.'); }
        return fail([400, 401, 403].includes(userResponse.status) ? 401 : 503, 'Cloud sign-in could not be verified.');
      }
      const user = await boundedJson(userResponse, 65536);
      if (!/^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/i.test(user.id ?? '') ||
        user.role !== 'authenticated' || user.is_anonymous === true || !user.email ||
        !user.email_confirmed_at || !Number.isFinite(Date.parse(user.email_confirmed_at)))
        return fail(403, 'A verified RigMD email account is required.');
      const replayKey = env.GEMINI_HISTORY_SECRET || serviceKey;
      if (!verifyReplay(prepared, user.id, providerModel, replayKey))
        return fail(400, 'Investigation history is invalid or expired. Start a new investigation.', 'invalid-request');
      enter('quota');
      const quotaResponse = await fetchImpl(`${config.projectUrl}/rest/v1/rpc/consume_rigmd_ai_quota`, {
        method: 'POST', headers: { apikey: serviceKey, 'Content-Type': 'application/json',
          ...(serviceKey.startsWith('ey') ? { Authorization: `Bearer ${serviceKey}` } : {}) },
        body: JSON.stringify({ p_user_id: user.id }), signal: timeoutSignal(CLOUD_TIMEOUT_MS.quota), redirect: 'error',
      });
      if (!quotaResponse.ok) { await quotaResponse.body?.cancel(); return fail(503, 'Cloud usage limits are temporarily unavailable.'); }
      const quota = await boundedJson(quotaResponse, 4096);
      if (!Array.isArray(quota) || quota.length !== 1 || typeof quota[0]?.allowed !== 'boolean')
        return fail(503, 'Cloud usage limits are temporarily unavailable.');
      if (!quota[0].allowed) {
        res.setHeader('Retry-After', String(Math.min(86400, Math.max(1, Number(quota[0].retry_after_seconds) || 60))));
        return fail(429, 'Cloud AI usage limit reached. Local diagnostics are still available.');
      }
      enter('provider');
      const googleResponse = await fetchImpl(`https://generativelanguage.googleapis.com/v1beta/models/${providerModel}:generateContent`, {
        method: 'POST', headers: { 'Content-Type': 'application/json', 'x-goog-api-key': env.GEMINI_API_KEY },
        body: JSON.stringify(prepared.body), signal: timeoutSignal(CLOUD_TIMEOUT_MS.provider), redirect: 'error',
      });
      if (!googleResponse.ok) {
        await googleResponse.body?.cancel();
        logger.warn('Cloud AI provider rejected request.', { requestId, model, providerModel, status: googleResponse.status });
        if (googleResponse.status === 504) return fail(504, 'Cloud generation timed out.', 'timed-out');
        if (googleResponse.status === 429) { res.setHeader('Retry-After', '60'); return fail(429, 'Cloud AI is busy. Try again later.'); }
        if ([400, 404].includes(googleResponse.status)) return fail(googleResponse.status, 'This cloud model could not serve the request.', 'model-rejected');
        return fail(502, 'Cloud AI could not complete this request.');
      }
      const data = await boundedJson(googleResponse, 256 * 1024);
      if (data?.promptFeedback?.blockReason && data.promptFeedback.blockReason !== 'BLOCK_REASON_UNSPECIFIED')
        return fail(422, 'Cloud AI declined this request.', 'blocked');
      if (!data || !Array.isArray(data.candidates) || data.candidates.length === 0) {
        logger.warn('Cloud AI provider returned no candidates.', { requestId, model, providerModel });
        return fail(502, 'Cloud AI returned an invalid response.');
      }
      const reportedFinish = data.candidates[0]?.finishReason;
      const finishReason = ['STOP', 'MAX_TOKENS', 'SAFETY', 'RECITATION'].includes(reportedFinish) ? reportedFinish : 'OTHER';
      logger.info?.('Cloud AI provider response.', { requestId, model, providerModel, status: googleResponse.status, finishReason });
      const result = diagnosticResponse(data, prepared, user.id, providerModel, replayKey);
      finishTiming();
      return res.status(200).json(result);
    } catch (error) {
      const timedOut = error?.name === 'TimeoutError' || error?.name === 'AbortError';
      logger.warn('Cloud AI request interrupted.', { requestId, stage, category: timedOut ? 'timeout' : 'upstream-failure' });
      return fail(timedOut ? 504 : 503,
        'Cloud AI is temporarily unavailable. Local diagnostics are still available.');
    }
  };
}
