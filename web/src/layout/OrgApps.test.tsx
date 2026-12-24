import { render, screen, waitFor } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, describe, expect, it, vi } from "vitest";
import { OrgAppsButton, OrgAppsList, orgAppsApi, type LauncherTile } from "./OrgApps";
import "../testCleanup";

const me = { launcherTiles: true };
vi.mock("../session", () => ({ useMe: () => me }));

function withQueries(node: React.ReactNode) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return <QueryClientProvider client={qc}>{node}</QueryClientProvider>;
}

const tile = (id: string, name: string, extra: Partial<LauncherTile> = {}): LauncherTile =>
  ({ id, name, url: `https://${id}.example.vn/`, description: null, hasIcon: false, ...extra });

afterEach(() => {
  vi.restoreAllMocks();
  me.launcherTiles = true;
});

describe("OrgApps (P-MAIL-18)", () => {
  it("lists the tiles in the given order as links that open in a new tab without a handle on BlueMail", () => {
    render(<OrgAppsList tiles={[tile("hr", "chấm công", { description: "Giờ vào, giờ ra" }), tile("wiki", "Wiki")]} />);
    const links = screen.getAllByRole("link");
    expect(links.map((a) => a.textContent)).toEqual(["Cchấm công", "WWiki"]);
    expect(links[0]!.getAttribute("href")).toBe("https://hr.example.vn/");
    expect(links[0]!.getAttribute("target")).toBe("_blank");
    expect(links[0]!.getAttribute("rel")).toBe("noopener noreferrer");
    expect(links[0]!.getAttribute("title")).toBe("Giờ vào, giờ ra");
    expect(links[1]!.hasAttribute("title")).toBe(false);
  });

  it("shows the switcher button only when the organisation has tiles", async () => {
    vi.spyOn(orgAppsApi, "tiles").mockResolvedValue([tile("hr", "HR")]);
    render(withQueries(<OrgAppsButton />));
    expect(await screen.findByRole("button", { name: "nav.orgApps" })).toBeTruthy();
  });

  it("hides the button when the tiles cannot be read, without an error on the page", async () => {
    const tiles = vi.spyOn(orgAppsApi, "tiles").mockRejectedValue(new Error("offline"));
    const { container } = render(withQueries(<OrgAppsButton />));
    await waitFor(() => expect(tiles).toHaveBeenCalled());
    expect(container.innerHTML).toBe("");
  });

  it("does not ask when the server has no BlueAdmin", async () => {
    me.launcherTiles = false;
    const tiles = vi.spyOn(orgAppsApi, "tiles").mockResolvedValue([tile("hr", "HR")]);
    const { container } = render(withQueries(<OrgAppsButton />));
    await new Promise((r) => setTimeout(r, 20));
    expect(tiles).not.toHaveBeenCalled();
    expect(container.innerHTML).toBe("");
  });
});
