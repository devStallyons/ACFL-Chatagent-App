import type { KeyboardEvent } from "react";
import type { Theme } from "../data/types";
import { MonitorIcon, MoonIcon, SunIcon } from "./Icons";

const options: { value: Theme; label: string; Icon: typeof SunIcon }[] = [
  { value: "light", label: "Light theme", Icon: SunIcon },
  { value: "dark", label: "Dark theme", Icon: MoonIcon },
  { value: "system", label: "System theme", Icon: MonitorIcon },
];

export function ThemeSwitch({ theme, onChange }: { theme: Theme; onChange: (theme: Theme) => void }) {
  // Arrow keys move between the options, as in any radio group.
  function handleKeyDown(event: KeyboardEvent<HTMLDivElement>) {
    if (!["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(event.key)) {
      return;
    }
    event.preventDefault();
    const step = event.key === "ArrowLeft" || event.key === "ArrowUp" ? -1 : 1;
    const index = options.findIndex((o) => o.value === theme);
    const next = options[(index + step + options.length) % options.length]!;
    onChange(next.value);
    event.currentTarget.querySelector<HTMLButtonElement>(`[data-value="${next.value}"]`)?.focus();
  }

  return (
    <div className="theme-switch" role="radiogroup" aria-label="Theme" onKeyDown={handleKeyDown}>
      {options.map(({ value, label, Icon }) => (
        <button
          key={value}
          type="button"
          role="radio"
          aria-checked={theme === value}
          aria-label={label}
          title={label}
          tabIndex={theme === value ? 0 : -1}
          data-value={value}
          onClick={() => onChange(value)}
        >
          <Icon />
        </button>
      ))}
    </div>
  );
}
