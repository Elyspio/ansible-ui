import { afterEach, expect, it, vi } from "vite-plus/test";
import { sha256, toBase64Url } from "@/core/webauthn/passkey";
import { signScheduleChange, type ScheduleEditing } from "./schedules";

vi.mock("@/core/api/client", () => ({ http: {} }));
afterEach(() => vi.unstubAllGlobals());

const editing: ScheduleEditing = {
	audience: "lab",
	playbooks: ["audit.yml"],
	limits: [""],
	relyingPartyId: "ansible.example.org",
	credentialIds: ["AQI"],
};

it("signs the exact change for the version the operator saw", async () => {
	const bytes = Uint8Array.from([1]).buffer;
	const get = vi.fn().mockResolvedValue({
		rawId: bytes,
		response: { clientDataJSON: bytes, authenticatorData: bytes, signature: bytes },
	});
	vi.stubGlobal("navigator", { credentials: { get } });
	const profile = {
		id: "audit",
		playbook: "audit.yml",
		limit: null,
		everyHours: 24,
		offsetMinutes: 120,
		timeoutMinutes: 20,
	};
	const { content, proof } = await signScheduleChange(
		{ action: "create", id: "audit", profile },
		{ version: 7, editing },
	);
	const { expires, nonce, ...change } = JSON.parse(content) as Record<string, string>;
	expect(change).toEqual({
		purpose: "ansible-ui/change-schedule/v1",
		audience: "lab",
		version: 7,
		action: "create",
		id: "audit",
		profile,
	});
	expect(nonce).toBeTruthy();
	expect(Date.parse(expires) - Date.now()).toBeLessThanOrEqual(600_000);
	expect(proof.challenge).toBe(await sha256(content));
	const { publicKey } = get.mock.calls[0][0] as { publicKey: PublicKeyCredentialRequestOptions };
	expect(toBase64Url(publicKey.challenge as Uint8Array)).toBe(proof.challenge);
});

it("signs nothing when the Rebond accepts no change", async () => {
	await expect(
		signScheduleChange(
			{ action: "delete", id: "a", profile: null },
			{ version: 1, editing: null },
		),
	).rejects.toThrow("no schedule change");
});
