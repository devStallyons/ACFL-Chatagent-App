import { useEffect, useState } from "react";
import { LogoMark } from "./components/Icons";
import type { User } from "./data/types";
import { showChatInAddress } from "./lib/address";
import { readSession, signOut } from "./lib/relay";
import { useTheme } from "./lib/theme";
import { ChatPage } from "./pages/ChatPage";
import { LoginPage } from "./pages/LoginPage";

/** Signed out: the login page. Signed in (also after a reload, while the relay's session lasts): the chat. */
export function App() {
  const [user, setUser] = useState<User | null | undefined>(undefined);
  const [theme, setTheme] = useTheme();

  useEffect(() => {
    let current = true;
    readSession()
      .then((found) => current && setUser(found))
      // The login page reports an unreachable relay itself.
      .catch(() => current && setUser(null));
    return () => {
      current = false;
    };
  }, []);

  async function handleSignOut() {
    try {
      await signOut();
    } finally {
      // The next user starts with a new chat.
      showChatInAddress(null);
      setUser(null);
    }
  }

  if (user === undefined) {
    return (
      <div className="splash" role="status" aria-label="Loading">
        <LogoMark width={48} height={48} />
        <span className="spinner" aria-hidden="true" />
      </div>
    );
  }

  return user ? (
    <ChatPage user={user} theme={theme} onThemeChange={setTheme} onSignOut={() => void handleSignOut()} />
  ) : (
    <LoginPage theme={theme} onThemeChange={setTheme} onSignIn={setUser} />
  );
}
