// The SignalR client, loaded on first use (only when push is on). Its own module so a test can make the
// download fail.
export const loadSignalR = () => import('@microsoft/signalr');
