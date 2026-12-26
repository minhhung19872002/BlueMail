import type { ComponentProps } from "react";
import { Button, Input } from "antd";
import { CloseCircleFilled, SearchOutlined } from "@ant-design/icons";
import { useTranslation } from "react-i18next";

/** antd's search box with its two buttons named in the person's language: they were announced as "search" and "close-circle". */
export function SearchInput(props: Omit<ComponentProps<typeof Input.Search>, "enterButton" | "allowClear" | "loading">) {
  const { t } = useTranslation();
  return <Input.Search {...props} allowClear={{ clearIcon: <CloseCircleFilled aria-label={t("common.clear")} /> }}
    enterButton={<Button icon={<SearchOutlined />} aria-label={t("common.search")} />} />;
}
