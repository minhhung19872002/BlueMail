import { render, screen } from "@testing-library/react";
import { Button } from "antd";
import { PlusOutlined, StarFilled } from "@ant-design/icons";
import { expect, it } from "vitest";
import i18n from "../i18n";
import { SearchInput } from "../SearchInput";
import { IconNames } from "./IconNames";
import "../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

it("a button is announced by its text, without the English name of its icon; also one that appears later", async () => {
  const page = (more: boolean) => <><IconNames /><Button icon={<PlusOutlined />}>{"Tạo bộ lọc"}</Button><StarFilled aria-label="3 trên 5 sao" />{more && <Button icon={<PlusOutlined />}>{"Chữ ký mới"}</Button>}</>;
  const { rerender } = render(page(false));
  expect(await screen.findByRole("button", { name: "Tạo bộ lọc" })).toBeTruthy();
  expect(screen.getByRole("img", { name: "3 trên 5 sao" })).toBeTruthy();
  rerender(page(true));
  expect(await screen.findByRole("button", { name: "Chữ ký mới" })).toBeTruthy();
});

it("the search button and the clear button are named in the person's language", async () => {
  await i18n.changeLanguage("vi");
  render(<><IconNames /><SearchInput aria-label="Tìm liên hệ" defaultValue="an" /></>);
  expect(await screen.findByRole("button", { name: "Tìm" })).toBeTruthy();
  expect(screen.getByRole("button", { name: "Xoá chữ đã gõ" })).toBeTruthy();
  await i18n.changeLanguage("en");
});
