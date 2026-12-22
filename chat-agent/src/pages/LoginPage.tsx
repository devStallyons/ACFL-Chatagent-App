import { useEffect, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import {
  AlertIcon,
  BuildingIcon,
  ChartIcon,
  ClockIcon,
  EyeIcon,
  EyeOffIcon,
  LockIcon,
  LogoMark,
  MailIcon,
  ShieldIcon,
  TrendUpIcon,
} from "../components/Icons";
import { ThemeSwitch } from "../components/ThemeSwitch";
import type { Tenant, Theme, User } from "../data/types";
import { loadTenants, RelayError, signIn } from "../lib/relay";

interface Errors {
  email?: string;
  password?: string;
}

const emailPattern = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;

function validate(email: string, password: string): Errors {
  const errors: Errors = {};
  if (!email.trim()) {
    errors.email = "Enter your email address.";
  } else if (!emailPattern.test(email.trim())) {
    errors.email = "Enter a valid email address, like name@company.com.";
  }
  if (!password) {
    errors.password = "Enter your password.";
  }
  return errors;
}

/** A still picture of an answer, so the first screen shows what the assistant does. */
function PreviewCard() {
  const bars = [
    { label: "North", width: 100, value: "₹1.64 Cr" },
    { label: "West", width: 80, value: "₹1.31 Cr" },
    { label: "South", width: 68, value: "₹1.12 Cr" },
    { label: "East", width: 46, value: "₹0.75 Cr" },
  ];

  return (
    <div className="preview" aria-hidden="true">
      <div className="preview-question">Sales by region last month?</div>
      <div className="preview-answer">
        <div className="preview-head">
          <span>Net sales, Nov 2026</span>
          <span className="preview-trend">
            <TrendUpIcon width={14} height={14} /> 8.4%
          </span>
        </div>
        <div className="preview-total">₹4.82 Cr</div>
        <ul className="preview-bars">
          {bars.map((bar) => (
            <li key={bar.label}>
              <span>{bar.label}</span>
              <span className="preview-track">
                <span style={{ width: `${bar.width}%` }} />
              </span>
              <span>{bar.value}</span>
            </li>
          ))}
        </ul>
      </div>
    </div>
  );
}

interface LoginPageProps {
  theme: Theme;
  onThemeChange: (theme: Theme) => void;
  onSignIn: (user: User) => void;
}

const lastTenantKey = "colorfly-chat-tenant";

function rememberedTenant(): string | null {
  try {
    return localStorage.getItem(lastTenantKey);
  } catch {
    return null;
  }
}

export function LoginPage({ theme, onThemeChange, onSignIn }: LoginPageProps) {
  const [tenants, setTenants] = useState<Tenant[] | null>(null);
  const [tenant, setTenant] = useState("");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [showPassword, setShowPassword] = useState(false);
  const [capsLock, setCapsLock] = useState(false);
  const [errors, setErrors] = useState<Errors>({});
  const [serverError, setServerError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);
  const emailRef = useRef<HTMLInputElement>(null);
  const passwordRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    let current = true;
    loadTenants()
      .then((list) => {
        if (!current) return;
        setTenants(list);
        const remembered = rememberedTenant();
        setTenant(list.find((t) => t.key === remembered)?.key ?? list[0]?.key ?? "");
      })
      .catch((error: unknown) => {
        if (!current) return;
        setTenants([]);
        setServerError(error instanceof RelayError ? error.message : "The sign-in service failed.");
      });
    return () => {
      current = false;
    };
  }, []);

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const found = validate(email, password);
    setErrors(found);
    if (found.email) {
      emailRef.current?.focus();
      return;
    }
    if (found.password) {
      passwordRef.current?.focus();
      return;
    }
    if (!tenant) {
      return;
    }

    setServerError(null);
    setSubmitting(true);
    try {
      const user = await signIn(tenant, email.trim(), password);
      try {
        localStorage.setItem(lastTenantKey, tenant);
      } catch {
        // Storage can be blocked; the first company is then offered next time.
      }
      onSignIn(user);
    } catch (error) {
      setServerError(error instanceof RelayError ? error.message : "The sign-in service failed.");
      setPassword("");
      setSubmitting(false);
      passwordRef.current?.focus();
    }
  }

  function checkCapsLock(event: KeyboardEvent<HTMLInputElement>) {
    setCapsLock(event.getModifierState("CapsLock"));
  }

  const loading = tenants === null;
  const noTenants = tenants !== null && tenants.length === 0;

  return (
    <div className="login">
      <aside className="login-brand">
        <div className="login-brand-top">
          <LogoMark width={40} height={40} />
          <span className="brand-name">Colorfly Assistant</span>
        </div>

        <div className="login-brand-body">
          <p className="login-eyebrow">Sales reporting</p>
          <p className="login-headline">Ask your sales data questions in plain language.</p>
          <PreviewCard />
          <ul className="login-points">
            <li>
              <span className="point-icon">
                <ClockIcon />
              </span>
              <span>
                <strong>Instant answers</strong>
                Figures, tables and summaries in seconds.
              </span>
            </li>
            <li>
              <span className="point-icon">
                <ChartIcon />
              </span>
              <span>
                <strong>Sales, dealers and products</strong>
                Compare periods and spot dealers who need attention.
              </span>
            </li>
            <li>
              <span className="point-icon">
                <ShieldIcon />
              </span>
              <span>
                <strong>Only your data</strong>
                You see the figures your role allows, nothing more.
              </span>
            </li>
          </ul>
        </div>

        <p className="login-brand-foot">© 2026 Colorfly</p>
      </aside>

      <main className="login-main">
        <div className="login-topbar">
          <ThemeSwitch theme={theme} onChange={onThemeChange} />
        </div>

        <div className="login-card">
          <div className="login-card-logo">
            <LogoMark width={44} height={44} />
          </div>
          <h1>Sign in to Colorfly Assistant</h1>
          <p className="muted">Welcome back. Use your portal email address and password.</p>

          {serverError && (
            <div className="form-alert" role="alert">
              <AlertIcon width={18} height={18} />
              <span>{serverError}</span>
            </div>
          )}

          <form className="login-form" onSubmit={(e) => void handleSubmit(e)} noValidate aria-busy={submitting}>
            <div className="field">
              <label htmlFor="tenant">Company</label>
              <div className="input-wrap select-wrap">
                <BuildingIcon className="input-icon" />
                <select
                  id="tenant"
                  value={tenant}
                  onChange={(e) => setTenant(e.target.value)}
                  disabled={submitting || loading || noTenants}
                >
                  {loading && <option value="">Loading…</option>}
                  {noTenants && <option value="">No company can sign in yet</option>}
                  {tenants?.map((t) => (
                    <option key={t.key} value={t.key}>
                      {t.name}
                    </option>
                  ))}
                </select>
              </div>
            </div>

            <div className="field">
              <label htmlFor="email">Email</label>
              <div className="input-wrap">
                <MailIcon className="input-icon" />
                <input
                  ref={emailRef}
                  id="email"
                  type="email"
                  autoComplete="username"
                  placeholder="name@company.com"
                  value={email}
                  onChange={(e) => setEmail(e.target.value)}
                  aria-invalid={errors.email ? true : undefined}
                  aria-describedby={errors.email ? "email-error" : undefined}
                  disabled={submitting}
                />
              </div>
              {errors.email && (
                <p id="email-error" className="field-error">
                  <AlertIcon width={15} height={15} />
                  {errors.email}
                </p>
              )}
            </div>

            <div className="field">
              <label htmlFor="password">Password</label>
              <div className="input-wrap has-action">
                <LockIcon className="input-icon" />
                <input
                  ref={passwordRef}
                  id="password"
                  type={showPassword ? "text" : "password"}
                  autoComplete="current-password"
                  placeholder="Enter your password"
                  value={password}
                  onChange={(e) => setPassword(e.target.value)}
                  onKeyDown={checkCapsLock}
                  onKeyUp={checkCapsLock}
                  onBlur={() => setCapsLock(false)}
                  aria-invalid={errors.password ? true : undefined}
                  aria-describedby={errors.password ? "password-error" : undefined}
                  disabled={submitting}
                />
                <button
                  type="button"
                  className="input-action"
                  onClick={() => setShowPassword((shown) => !shown)}
                  aria-label={showPassword ? "Hide password" : "Show password"}
                  aria-pressed={showPassword}
                >
                  {showPassword ? <EyeOffIcon /> : <EyeIcon />}
                </button>
              </div>
              {errors.password && (
                <p id="password-error" className="field-error">
                  <AlertIcon width={15} height={15} />
                  {errors.password}
                </p>
              )}
              {capsLock && (
                <p className="field-hint" role="status">
                  Caps Lock is on.
                </p>
              )}
            </div>

            <button
              type="submit"
              className="button button-primary button-block button-lg"
              disabled={submitting || loading || noTenants}
            >
              {submitting ? (
                <>
                  <span className="spinner" aria-hidden="true" />
                  Signing in…
                </>
              ) : (
                "Sign in"
              )}
            </button>
          </form>

          <p className="preview-note">
            <span className="badge">Dev</span>
            Signs in with the email and password of the portal user list. For development and testing only.
          </p>
        </div>
      </main>
    </div>
  );
}
