import { useEffect, useState } from "react";
import type { Theme } from "../data/types";

const storageKey = "colorfly-chat-theme";

function stored(): Theme {
  try {
    const value = localStorage.getItem(storageKey);
    return value === "light" || value === "dark" ? value : "system";
  } catch {
    return "system";
  }
}

/** The colours follow `color-scheme` through `light-dark()`, so a theme only has to set that. */
export function useTheme(): [Theme, (theme: Theme) => void] {
  const [theme, setTheme] = useState<Theme>(stored);

  useEffect(() => {
    document.documentElement.style.colorScheme = theme === "system" ? "" : theme;
    try {
      if (theme === "system") {
        localStorage.removeItem(storageKey);
      } else {
        localStorage.setItem(storageKey, theme);
      }
    } catch {
      // Storage can be blocked: the theme then lasts for this visit only.
    }
  }, [theme]);

  return [theme, setTheme];
}
