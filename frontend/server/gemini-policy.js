// The server owns model, request-size, and output-cost bounds.
export const REQUEST_BYTES = 128 * 1024;
// Keep the names used by existing desktop builds during the proxy rollout.
export const MODEL_ROUTES = new Map([
  ['gemini-3.6-flash', 'gemini-3.6-flash'],
  ['gemini-3.8-flash', 'gemini-3.8-flash'],
  ['gemini-3.5-flash-lite', 'gemini-3.5-flash-lite'],
  ['gemini-3.5-flash', 'gemini-3.6-flash'],
  ['gemini-2.5-flash', 'gemini-3.5-flash-lite'],
]);
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const name = value => typeof value === 'string' && /^[a-z][a-z0-9_]{0,63}$/.test(value);
const keys = (value, allowed) => object(value) && Object.keys(value).every(key => allowed.includes(key));
const callId = value => value === undefined || (typeof value === 'string' && value.length > 0 && value.length <= 256);
const signature = value => typeof value === 'string' && /^[A-Za-z0-9+/_-]+={0,2}$/.test(value);

export function validatePayload(payload, model) {
  const providerModel = MODEL_ROUTES.get(model);
  if (!providerModel || !keys(payload, ['contents', 'systemInstruction', 'tools', 'toolConfig', 'generationConfig'])) return null;
  if (!Array.isArray(payload.contents) || payload.contents.length < 1 || payload.contents.length > 40) return null;
  const validParts = (parts, role) => Array.isArray(parts) && parts.length > 0 && parts.length <= 32 && parts.every(part => {
    if (!keys(part, ['text', 'functionCall', 'functionResponse', 'thoughtSignature', 'thought'])) return false;
    const values = ['text', 'functionCall', 'functionResponse'].filter(key => Object.hasOwn(part, key));
    const signed = Object.hasOwn(part, 'thoughtSignature');
    if (signed && (role !== 'model' || !signature(part.thoughtSignature))) return false;
    if (Object.hasOwn(part, 'thought') && (role !== 'model' || typeof part.thought !== 'boolean')) return false;
    if (values.length === 0) return signed;
    if (values.length !== 1) return false;
    if ('text' in part) return typeof part.text === 'string' && part.text.length <= 65536;
    if ('functionCall' in part) return role === 'model' && keys(part.functionCall, ['name', 'args', 'id']) &&
      name(part.functionCall.name) && (part.functionCall.args === undefined || object(part.functionCall.args)) && callId(part.functionCall.id);
    return role !== 'model' && keys(part.functionResponse, ['name', 'response', 'id']) &&
      name(part.functionResponse.name) && object(part.functionResponse.response) && callId(part.functionResponse.id);
  });
  if (!payload.contents.every(content => keys(content, ['role', 'parts']) &&
    (content.role === undefined || ['user', 'model'].includes(content.role)) && validParts(content.parts, content.role))) return null;
  if (payload.systemInstruction !== undefined &&
    (!keys(payload.systemInstruction, ['parts', 'role']) || !Array.isArray(payload.systemInstruction.parts) ||
      !payload.systemInstruction.parts.every(part => keys(part, ['text']) && typeof part.text === 'string') ||
      !validParts(payload.systemInstruction.parts))) return null;
  if (payload.tools !== undefined && (!Array.isArray(payload.tools) || payload.tools.length > 1 ||
    !payload.tools.every(tool => keys(tool, ['functionDeclarations']) && Array.isArray(tool.functionDeclarations) &&
      tool.functionDeclarations.length <= 32 && tool.functionDeclarations.every(declaration =>
        keys(declaration, ['name', 'description', 'parameters']) && name(declaration.name) &&
        (declaration.description === undefined || typeof declaration.description === 'string') &&
        (declaration.parameters === undefined || object(declaration.parameters)))))) return null;
  if (payload.toolConfig !== undefined && (!keys(payload.toolConfig, ['functionCallingConfig']) ||
    !keys(payload.toolConfig.functionCallingConfig, ['mode', 'allowedFunctionNames']) ||
    !['AUTO', 'ANY', 'NONE', 'VALIDATED'].includes(payload.toolConfig.functionCallingConfig.mode) ||
    (payload.toolConfig.functionCallingConfig.allowedFunctionNames !== undefined &&
      (!Array.isArray(payload.toolConfig.functionCallingConfig.allowedFunctionNames) ||
        !payload.toolConfig.functionCallingConfig.allowedFunctionNames.every(name))))) return null;
  const generation = payload.generationConfig ?? {};
  if (!keys(generation, ['temperature', 'maxOutputTokens', 'thinkingConfig', 'candidateCount', 'responseMimeType'])) return null;
  if (generation.maxOutputTokens !== undefined && (!Number.isInteger(generation.maxOutputTokens) || generation.maxOutputTokens < 1)) return null;
  if (generation.temperature !== undefined && (typeof generation.temperature !== 'number' || generation.temperature < 0 || generation.temperature > 2)) return null;
  if (generation.responseMimeType !== undefined && !['text/plain', 'application/json'].includes(generation.responseMimeType)) return null;
  const thinkingLevel = providerModel === 'gemini-3.8-flash' ? 'low'
    : providerModel === 'gemini-3.5-flash-lite' && !payload.tools?.length ? 'minimal' : 'medium';
  return { ...payload, generationConfig: {
    maxOutputTokens: Math.min(generation.maxOutputTokens ?? 2048, 2048),
    ...(generation.responseMimeType ? { responseMimeType: generation.responseMimeType } : {}),
    thinkingConfig: { thinkingLevel } } };
}
