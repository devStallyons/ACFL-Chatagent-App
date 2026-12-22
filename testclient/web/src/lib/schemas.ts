import { Validator, type Schema } from "@cfworker/json-schema";

export interface SchemaCheck {
  /** "none": there is no schema for this frame, for example a step or an MVP event. */
  result: "pass" | "fail" | "none";
  path?: string;
  message?: string;
}

/** The contract files themselves, so the panel checks what the agent is tested against. This validator needs no eval. */
const files = import.meta.glob<Schema>("../../../../contracts/events/*.v1.json", { eager: true, import: "default" });

const validators = new Map(
  Object.entries(files).map(([path, schema]) => {
    const name = path.slice(path.lastIndexOf("/") + 1).replace(".v1.json", "");
    return [name, new Validator(schema, "2020-12", false)] as const;
  }),
);

export function checkSchema(name: string, value: unknown): SchemaCheck {
  const validator = validators.get(name);
  if (!validator) {
    return { result: "none" };
  }

  const { valid, errors } = validator.validate(value);
  if (valid) {
    return { result: "pass" };
  }

  // Parents repeat the failure of their children: the longest path names the field itself.
  const deepest = errors.reduce<(typeof errors)[number] | undefined>(
    (best, error) => (!best || error.instanceLocation.length >= best.instanceLocation.length ? error : best),
    undefined,
  );
  return {
    result: "fail",
    path: deepest?.instanceLocation.replace(/^#/, "") || "/",
    message: deepest?.error ?? "not valid",
  };
}
