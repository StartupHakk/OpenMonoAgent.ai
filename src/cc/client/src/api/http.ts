export class ApiError extends Error {
  status: number;
  code: string;
  detail?: string;
  body: Record<string, unknown>;

  constructor(status: number, code: string, detail: string | undefined, body: Record<string, unknown>) {
    super(detail || code);
    this.status = status;
    this.code = code;
    this.detail = detail;
    this.body = body;
  }
}

export async function send<T>(method: string, path: string, body?: unknown): Promise<T> {
  const headers: Record<string, string> = {};
  if (body !== undefined) headers["Content-Type"] = "application/json";
  if (method !== "GET" && method !== "HEAD") headers["X-OpenMono-Request"] = "1";
  const res = await fetch(path, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  const parsed = text ? JSON.parse(text) as Record<string, unknown> : {};
  if (!res.ok) {
    const code = typeof parsed.error === "string" ? parsed.error : "request_failed";
    const detail = typeof parsed.detail === "string" ? parsed.detail : undefined;
    throw new ApiError(res.status, code, detail, parsed);
  }
  return parsed as T;
}
