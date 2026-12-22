import "@testing-library/jest-dom/vitest";
import { cleanup } from "@testing-library/react";
import { afterEach, vi } from "vitest";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  Reflect.deleteProperty(navigator, "mediaDevices");
  localStorage.clear();
  // The open chat is kept in the address (lib/address.ts).
  history.replaceState(null, "", "/");
  document.documentElement.style.colorScheme = "";
});

// jsdom has no layout, so the message list cannot scroll.
Element.prototype.scrollIntoView = function scrollIntoView() {};
