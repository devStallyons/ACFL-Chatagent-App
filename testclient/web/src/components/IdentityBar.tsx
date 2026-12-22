import { useId, useState } from "react";
import { defaultIdentity, isAllowed, isUserCode, PRESET_NAME_MAX, ROLES, type Preset } from "../lib/identity";
import type { Identity, RelayConfig } from "../lib/types";

interface Props {
  config: RelayConfig;
  identity: Identity;
  threadId: string;
  presets: Preset[];
  disabled: boolean;
  onChange: (identity: Identity) => void;
  onPresetsChange: (presets: Preset[]) => void;
  onNewThread: () => void;
}

/** The identity simulator of E03 section 5.11.2. On phones it folds into one line. */
export function IdentityBar({
  config,
  identity,
  threadId,
  presets,
  disabled,
  onChange,
  onPresetsChange,
  onNewThread,
}: Props) {
  const [expanded, setExpanded] = useState(false);
  const id = useId();
  const tenant = config.tenants.find((option) => option.key === identity.tenant) ?? config.tenants[0]!;
  const listed = tenant.allowedIdentities ?? [];
  const fixed = config.environment === "Staging";
  const roles = fixed
    ? ROLES.filter((role) => listed.some((entry) => entry.userCode === identity.userCode && entry.role === role))
    : ROLES;

  function changeUserCode(userCode: string) {
    const role = fixed
      ? (listed.find((entry) => entry.userCode === userCode && entry.role === identity.role) ??
          listed.find((entry) => entry.userCode === userCode))!.role
      : identity.role;
    onChange({ ...identity, userCode, role });
  }

  return (
    <section className="identity" aria-label="Identity simulator">
      <button
        type="button"
        className="identity-summary"
        aria-expanded={expanded}
        aria-controls={`${id}-fields`}
        onClick={() => setExpanded(!expanded)}
      >
        <span>
          {tenant.displayName}, {identity.userCode || "no USER_CODE"} / {identity.role}, {identity.client}
        </span>
        <span aria-hidden="true">{expanded ? "Hide" : "Change"}</span>
      </button>

      <div id={`${id}-fields`} className={expanded ? "identity-fields expanded" : "identity-fields"}>
        <fieldset disabled={disabled}>
          <legend className="sr-only">Simulated identity</legend>

          <label>
            <span>Tenant</span>
            <select
              value={identity.tenant}
              onChange={(event) => {
                const next = config.tenants.find((option) => option.key === event.target.value)!;
                onChange(defaultIdentity(next, identity.client));
              }}
            >
              {config.tenants.map((option) => (
                <option key={option.key} value={option.key}>
                  {option.displayName} ({option.key})
                </option>
              ))}
            </select>
          </label>

          {fixed ? (
            <label>
              <span>USER_CODE</span>
              <select value={identity.userCode} onChange={(event) => changeUserCode(event.target.value)}>
                {[...new Set(listed.map((entry) => entry.userCode))].map((userCode) => (
                  <option key={userCode}>{userCode}</option>
                ))}
              </select>
            </label>
          ) : (
            <UserCodeInput
              key={identity.userCode}
              value={identity.userCode}
              suggestions={listed.map((entry) => entry.userCode)}
              onCommit={changeUserCode}
            />
          )}

          <label>
            <span>Portal role</span>
            <select value={identity.role} onChange={(event) => onChange({ ...identity, role: event.target.value })}>
              {roles.map((role) => (
                <option key={role}>{role}</option>
              ))}
            </select>
          </label>

          <label>
            <span>Client type</span>
            <select value={identity.client} onChange={(event) => onChange({ ...identity, client: event.target.value })}>
              {config.clientTypes.map((client) => (
                <option key={client}>{client}</option>
              ))}
            </select>
          </label>

          <PresetControls
            config={config}
            identity={identity}
            listed={listed}
            presets={presets}
            onChange={onChange}
            onPresetsChange={onPresetsChange}
          />
        </fieldset>

        <div className="thread-id">
          <span className="muted">
            Thread <code>{threadId}</code>
          </span>
          <button type="button" disabled={disabled} onClick={onNewThread}>
            New thread
          </button>
        </div>
      </div>
    </section>
  );
}

/** Free entry, Development only. The value counts when the field is left, because each change starts a new thread. */
function UserCodeInput({
  value,
  suggestions,
  onCommit,
}: {
  value: string;
  suggestions: string[];
  onCommit: (value: string) => void;
}) {
  const [text, setText] = useState(value);
  const id = useId();
  const valid = isUserCode(text);
  const commit = () => {
    if (text !== value) {
      onCommit(text);
    }
  };

  return (
    <label>
      <span>USER_CODE</span>
      <input
        value={text}
        list={`${id}-codes`}
        autoComplete="off"
        autoCapitalize="off"
        spellCheck={false}
        aria-invalid={!valid}
        aria-describedby={valid ? undefined : `${id}-error`}
        onChange={(event) => setText(event.target.value)}
        onBlur={commit}
        onKeyDown={(event) => {
          if (event.key === "Enter") {
            commit();
          }
        }}
      />
      <datalist id={`${id}-codes`}>
        {[...new Set(suggestions)].map((code) => (
          <option key={code} value={code} />
        ))}
      </datalist>
      {!valid && (
        <span id={`${id}-error`} className="field-error">
          1-64 of A-Z a-z 0-9 . _ : / -
        </span>
      )}
    </label>
  );
}

function PresetControls({
  config,
  identity,
  listed,
  presets,
  onChange,
  onPresetsChange,
}: Pick<Props, "config" | "identity" | "presets" | "onChange" | "onPresetsChange"> & {
  listed: { userCode: string; role: string; label: string }[];
}) {
  const [name, setName] = useState<string | null>(null);
  const id = useId();
  const usable = presets.filter(
    (preset) => config.clientTypes.includes(preset.client) && isAllowed(config, preset),
  );
  const saved = presets.find(
    (preset) =>
      preset.tenant === identity.tenant &&
      preset.userCode === identity.userCode &&
      preset.role === identity.role &&
      preset.client === identity.client,
  );
  const trimmed = name?.trim() ?? "";
  // Characters, counted like the message: code points, not UTF-16 units.
  const nameLength = [...trimmed].length;
  const nameFits = nameLength >= 1 && nameLength <= PRESET_NAME_MAX;

  function save() {
    if (nameFits) {
      onPresetsChange([...presets.filter((preset) => preset.name !== trimmed), { name: trimmed, ...identity }]);
      setName(null);
    }
  }

  return (
    <div className="presets">
      <label>
        <span>Preset</span>
        <select
          value=""
          onChange={(event) => {
            const [source, index] = event.target.value.split(":");
            if (source === "listed") {
              const { userCode, role } = listed[Number(index)]!;
              onChange({ ...identity, userCode, role });
            } else {
              const { tenant, userCode, role, client } = usable[Number(index)]!;
              onChange({ tenant, userCode, role, client });
            }
          }}
        >
          <option value="" disabled>
            Choose
          </option>
          {listed.length > 0 && (
            <optgroup label="Configured">
              {listed.map((entry, index) => (
                <option key={`${entry.userCode}|${entry.role}`} value={`listed:${index}`}>
                  {entry.label}
                </option>
              ))}
            </optgroup>
          )}
          {usable.length > 0 && (
            <optgroup label="Saved in this browser">
              {usable.map((preset, index) => (
                <option key={preset.name} value={`saved:${index}`}>
                  {preset.name}
                </option>
              ))}
            </optgroup>
          )}
        </select>
      </label>

      {name === null ? (
        <>
          <button type="button" disabled={!isAllowed(config, identity)} onClick={() => setName("")}>
            Save preset
          </button>
          {saved && (
            <button
              type="button"
              onClick={() => onPresetsChange(presets.filter((preset) => preset !== saved))}
              aria-label={`Delete preset ${saved.name}`}
            >
              Delete preset
            </button>
          )}
        </>
      ) : (
        <>
          <label>
            <span>Preset name</span>
            <input
              autoFocus
              value={name}
              aria-invalid={name !== "" && !nameFits}
              aria-describedby={`${id}-name`}
              onChange={(event) => setName(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === "Enter") {
                  save();
                } else if (event.key === "Escape") {
                  setName(null);
                }
              }}
            />
            <span id={`${id}-name`} className={name !== "" && !nameFits ? "field-error" : "muted"}>
              1-{PRESET_NAME_MAX} characters
            </span>
          </label>
          <button type="button" disabled={!nameFits} onClick={save}>
            Save
          </button>
          <button type="button" onClick={() => setName(null)}>
            Cancel
          </button>
        </>
      )}
    </div>
  );
}
