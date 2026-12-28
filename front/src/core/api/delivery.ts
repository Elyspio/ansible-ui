import { useQuery } from "@tanstack/react-query";
import { appVersion } from "@/config/runtime";
import { qk } from "@/core/api/queries";
import { http } from "@/core/api/client";

/** What answers the API requests of this browser. */
export interface Delivery {
	/** The request carried the header that selects Canary. */
	canaryRequested: boolean;
	/** Image tag of the API. Null outside a deployment. */
	version: string | null;
}

export interface DeliveryNotice {
	severity: "info" | "warning";
	text: string;
	/** The page and the API no longer come from the same version. */
	reload?: boolean;
}

function slot(version: string | null | undefined) {
	const pr = /^pr-(\d+)-/.exec(version ?? "")?.[1];
	if (pr) return `Canary of PR #${pr}`;
	return version?.startsWith("main-") ? "production" : null;
}

/**
 * Tells which version is in use as soon as Canary is involved. Marked requests reach production while no
 * Canary is deployed, and a page left open can outlive its Canary: neither may pass for a test of the PR.
 */
export function describeDelivery(page: string, delivery?: Delivery): DeliveryNotice | null {
	const shown = slot(page);
	const answering = slot(delivery?.version);
	if (!shown) return null;
	if (answering && answering !== shown)
		return {
			severity: "warning",
			text: `This page is from ${shown}, but ${answering} now answers its requests.`,
			reload: true,
		};
	if (shown !== "production")
		return { severity: "info", text: `${shown}, on production data. Version ${page}` };
	return delivery?.canaryRequested
		? {
				severity: "warning",
				text: `No Canary is deployed: this is production. Version ${page}`,
			}
		: null;
}

export function useDeliveryNotice() {
	const { data } = useQuery({
		queryKey: qk.delivery,
		queryFn: async () => (await http.get<Delivery>("/api/delivery")).data,
		refetchInterval: 30000,
	});
	return describeDelivery(appVersion, data);
}
