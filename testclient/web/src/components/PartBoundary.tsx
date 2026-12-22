import { Component, type ReactNode } from "react";

/** Keeps the page alive when a part of an answer does not have the shape of the contract. */
export class PartBoundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  override state = { failed: false };

  static getDerivedStateFromError() {
    return { failed: true };
  }

  override render() {
    return this.state.failed ? (
      <p className="notice warning">This part could not be shown. See its frame in the developer panel.</p>
    ) : (
      this.props.children
    );
  }
}
