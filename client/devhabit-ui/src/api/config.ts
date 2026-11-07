export const API_BASE_URL = import.meta.env.VITE_API_BASE_URL || 'https://localhost:5001';

export async function handleApiResponse<T>(response: Response): Promise<T> {
  // error responses may have an empty body (e.g. a bare 401)
  const data = await response.json().catch(() => null);

  if (!response.ok) {
    // the API answers with ProblemDetails: the message is in detail/title, not message
    const errors = data?.errors ? Object.values(data.errors as Record<string, string>).join(' ') : '';
    throw new Error(
      errors || data?.detail || data?.title || data?.message || `HTTP error! status: ${response.status}`
    );
  }

  return data as T;
}
