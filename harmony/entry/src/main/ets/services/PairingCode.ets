export function normalizePairingCode(value: string): string {
  return value.replace(/[\s-]/g, '').toUpperCase();
}

export function isPairingCode(token: string): boolean {
  // Keep the previous receiver format for saved connections and outstanding requests.
  return typeof token === 'string' && /^(?:[0-9]{6}|[A-F0-9]{12})$/.test(token);
}

export function pairingCode(value: string): string {
  const token = normalizePairingCode(value);
  if (!isPairingCode(token)) {
    throw new Error('请输入电脑接收端显示的 6 位数字配对码。');
  }
  return token;
}
