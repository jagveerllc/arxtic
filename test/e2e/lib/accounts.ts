// What a person does in the account center, through the test API of the stand-in for Accounts
// (@jagveerllc/platform/test-accounts, whose README lists the requests). The app hears of a change with the person's next token.
import { ACCOUNTS } from './env.ts';

export type Role = 'viewer' | 'member' | 'admin' | 'owner';
export type AccountsWorkspace = { id: string; slug: string; name: string; kind: 'personal' | 'team' };
export type Person = { sub: string; username: string; name: string; workspaces: AccountsWorkspace[] };

/** A request to `/test`, which must succeed; its JSON, or null for an empty answer. */
export async function accounts<T = unknown>(method: string, path: string, body?: object): Promise<T> {
  const res = await fetch(`${ACCOUNTS}/test${path}`, {
    method,
    headers: { 'Content-Type': 'application/json' },
    body: body && JSON.stringify(body),
  });
  const text = await res.text();
  if (!res.ok) throw new Error(`Accounts: ${method} ${path}: ${res.status} ${text}`);
  return (text ? JSON.parse(text) : null) as T;
}
