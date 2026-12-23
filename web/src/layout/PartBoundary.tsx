import { Component, type ReactNode } from "react";
import { Button, Result } from "antd";
import { useTranslation } from "react-i18next";

/**
 * A part of the page that fails stays its own problem. After an update a page left open asks for code that is gone: without this
 * the whole app went blank, the letter being written with it (BUG-535). `at`: another place clears the failure.
 */
export class PartBoundary extends Component<{ at?: string; children: ReactNode }, { failedAt: string | null }> {
  override state = { failedAt: null as string | null };

  static getDerivedStateFromProps(p: { at?: string }, s: { failedAt: string | null }) {
    return s.failedAt !== null && s.failedAt !== "?" && s.failedAt !== (p.at ?? "") ? { failedAt: null } : null;
  }

  static getDerivedStateFromError() {
    return { failedAt: "?" };
  }

  override componentDidCatch() {
    this.setState({ failedAt: this.props.at ?? "" });
  }

  override render() {
    return this.state.failedAt === null ? this.props.children : <Failed />;
  }
}

function Failed() {
  const { t } = useTranslation();
  return (
    <Result status="warning" title={t("errors.partFailed")} subTitle={t("errors.partFailedText")}
      extra={<Button type="primary" onClick={() => window.location.reload()}>{t("errors.reload")}</Button>} />
  );
}
