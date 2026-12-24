/// <reference types="vite/client" />

// The plugin SDK also compiles GameplayPreview without the desktop bridge module.
export {};
type WebView = { releaseBuffer?: (buffer: ArrayBuffer) => void; postMessage: (value: any) => void;
  postMessageWithAdditionalObjects?: (value: any, objects: ArrayLike<any>) => void; addEventListener: (name: string, handler: (event: MessageEvent) => void) => void;
  removeEventListener: (name: string, handler: (event: MessageEvent) => void) => void };
declare global { interface Window { chrome?: { webview?: WebView } } }
