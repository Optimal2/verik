import {chooseInitialLanguage, dictionaries, translate} from "./i18n.js";

const byId = (id) => document.getElementById(id);
const languageStorageKey = "vdo.demo.language";
let currentState = null;
let currentLanguage = "en";
let busy = false;
let tamperedAvailable = false;
let globalView = null;
const resultViews = new Map();
const technicalViews = new Map();

function node(tag, text, className = "") {
  const element = document.createElement(tag);
  if (text !== undefined && text !== null) element.textContent = String(text);
  if (className) element.className = className;
  return element;
}

function t(key, parameters = {}) {
  return translate(currentLanguage, key).replace(/\{([a-zA-Z0-9_]+)\}/g, (match, name) =>
    Object.hasOwn(parameters, name) ? String(parameters[name]) : match);
}

function errorMessage(code) {
  const key = `error.${code || "internal"}`;
  return dictionaries.en[key] || dictionaries.sv[key] ? t(key) : t("error.unknown");
}

function readStoredLanguage() {
  try {
    return window.localStorage.getItem(languageStorageKey);
  } catch {
    return null;
  }
}

function storeLanguage(language) {
  try {
    window.localStorage.setItem(languageStorageKey, language);
  } catch {
    // Storage can be unavailable in a restricted browser; the active page still works.
  }
}

function identityLabel(keyId) {
  return currentState?.identities.find((identity) => identity.key.key_id === keyId)?.label ?? t("identity.unknown");
}

async function api(path, options = {}) {
  if (!path.startsWith("/demo/")) throw {code: "internal"};
  const response = await fetch(path, options);
  const text = await response.text();
  let body;
  try {
    body = text ? JSON.parse(text) : null;
  } catch {
    throw {code: "internal"};
  }
  if (!response.ok) {
    throw {
      code: body?.code ?? "internal",
      details: body?.details ?? null,
    };
  }
  return {body, response};
}

function post(path, body) {
  return api(path, {
    method: "POST",
    headers: body === undefined ? {} : {"Content-Type": "application/json"},
    body: body === undefined ? undefined : JSON.stringify(body),
  });
}

function renderTechnical(step) {
  byId(`technical-${step}`).textContent = technicalViews.has(step)
    ? JSON.stringify(technicalViews.get(step), null, 2)
    : "";
}

function showTechnical(step, exchanges) {
  technicalViews.set(step, exchanges);
  renderTechnical(step);
}

function showVerificationTechnical(step, request, result, response) {
  showTechnical(step, [{
    verifier: "Vdo.Cli VdoCliApplication.Run",
    request,
    result,
    exit_code: Number(response.headers.get("X-Vdo-Verifier-Exit-Code")),
    service_running: response.headers.get("X-Vdo-Service-Running") === "true",
  }]);
}

function verificationContent(result, extras = []) {
  const valid = result.result === "VALID_AS_EXPORTED";
  const wrapper = node("div", undefined, `verification ${valid ? "is-valid" : "is-invalid"}`);
  wrapper.append(node("p", t(valid ? "verification.valid" : "verification.invalid"), "outcome"));
  wrapper.append(node("p", valid ? t("verification.validMessage") : errorMessage(result.error_code)));
  if (result.error_code) wrapper.append(node("p", t("verification.errorCode", {code: result.error_code}), "error-code"));
  if (result.object_id) {
    const facts = node("dl", undefined, "object-facts");
    const rows = [
      [t("object.id"), result.object_id],
      [t("verification.stateAtExport"), result.state],
      [t("verification.headSequence"), result.head_sequence],
      [t("verification.headEventHash"), result.head_event_hash],
      [t("verification.exportedAt"), result.exported_at],
      [t("verification.trustArchiveVersion"), result.trust_archive_version],
    ];
    for (const [label, value] of rows) {
      facts.append(node("dt", label), node("dd", value ?? "—"));
    }
    wrapper.append(facts);
  }
  if (result.revocation_notice) wrapper.append(node("p", t("verification.revoked"), "warning"));
  if (result.historical_notice) wrapper.append(node("p", t("verification.historical"), "warning"));
  wrapper.append(node("p", t("verification.currentState"), "small"));
  wrapper.append(node("p", `current_register_state_checked: ${result.current_register_state_checked}`, "small"));
  if (result.anchor_checks?.length) {
    const sqlBatch = result.anchor_checks.some((check) => check.protocol_version === "vdo-postgresql-scootercoin-anchor-v1");
    wrapper.append(node("p", t(sqlBatch ? "verification.sqlAnchorNotice" : "verification.anchorNotice"), "warning"));
    if (!sqlBatch) wrapper.append(node("p", t("verification.registerModelNotice"), "small"));
  }
  for (const extra of extras) {
    wrapper.append(node("p", t(extra.key, extra.parameters), extra.className));
  }
  return wrapper;
}

function renderFacts(container, rows) {
  const list = node("dl", undefined, "object-facts");
  for (const [label, value] of rows) {
    list.append(node("dt", label), node("dd", value ?? "—"));
  }
  container.replaceChildren(list);
}

function renderRegister(state) {
  renderFacts(byId("register-status"), [
    [t("register.adapter"), state.register.adapter],
    [t("register.track"), state.register.track],
    [t("register.network"), state.register.network],
    [t("register.protocol"), state.register.protocol_version],
    [t("register.finality"), state.register.finality_rule],
    [t("register.persistent"), t(state.register.persistent ? "common.yes" : "common.no")],
  ]);
  byId("service-state").textContent = t(state.service_running ? "service.running" : "service.stopped");
  byId("service-state").className = state.service_running ? "service-running" : "service-stopped";
}

function renderObject(state) {
  if (!state.object) {
    byId("object-summary").replaceChildren(node("p", t("object.none")));
    return;
  }
  renderFacts(byId("object-summary"), [
    [t("object.id"), state.object_id],
    [t("object.issuer"), identityLabel(state.object.issuer.key_id)],
    [t("object.firstOwner"), identityLabel(state.object.owner.key_id)],
    [t("object.register"), `${state.object.register.track} / ${state.object.register.protocol_version}`],
    [t("object.hash"), state.object_hash],
    [t("object.currentSequence"), state.head?.sequence],
    [t("object.currentOwner"), state.head ? identityLabel(state.head.owner.key_id) : "—"],
    [t("object.state"), state.head ? `${state.head.state}; ${t("object.receipt")}: ${state.head.receipt_status}` : "—"],
    [t("object.exportedProof"), state.proof ? `${state.proof.format}, ${state.proof.proof_id}` : t("common.none")],
  ]);
}

function renderTimeline(state) {
  const list = node("ol", undefined, "timeline");
  for (const event of state.history ?? []) {
    const isHead = event.event_hash === state.head?.event_hash;
    const item = node("li", undefined, `timeline-event${isHead ? " current-head" : ""}`);
    const operationKey = event.operation === "issue" ? "timeline.issue" : event.operation === "transfer" ? "timeline.transfer" : "timeline.revoke";
    const title = t("timeline.sequence", {sequence: event.sequence, title: t(operationKey)});
    item.append(node("h3", `${title}${isHead ? ` — ${t("timeline.currentHead")}` : ""}`));
    const actor = identityLabel(event.actor.key_id);
    const recipient = event.recipient ? identityLabel(event.recipient.key_id) : t("timeline.noRecipient");
    item.append(node("p", `${actor} → ${recipient}`));
    if (isHead && event.recipient) {
      item.append(node("p", t("timeline.currentOwner", {owner: identityLabel(event.recipient.key_id)}), "current-owner"));
    }
    const time = node("time", event.occurred_at);
    time.setAttribute("datetime", event.occurred_at);
    item.append(time);
    item.append(node("code", event.event_hash, "full-hash"));
    list.append(item);
  }
  if (!(state.history ?? []).length) list.append(node("li", t("timeline.empty")));
  byId("event-timeline").replaceChildren(list);
}

function renderIdentities(state) {
  const list = node("ul", undefined, "identity-list");
  for (const identity of state.identities) {
    const item = node("li");
    item.append(
      node("strong", identity.label),
      node("span", t("identity.badge"), "synthetic-badge"),
      node("span", `${t("identity.role")}: ${identity.role}`),
      node("code", identity.key.key_id),
      node("code", `public_key: ${identity.key.public_key}`),
      node("span", `suite: ${identity.key.suite}`),
    );
    list.append(item);
  }
  byId("testdata-list").replaceChildren(list);
}

function renderAdapter(state) {
  const postgresql = state.adapter_choices.find((choice) => choice.id === "postgresql");
  byId("postgresql-option").disabled = !postgresql.enabled;
  byId("postgresql-disabled-reason").hidden = postgresql.enabled;
  byId("adapter-select").value = state.adapter;
  byId("adapter-select").disabled = busy;
}

function renderReceipt(state) {
  const receipt = state.receipt;
  byId("receipt-empty").hidden = Boolean(receipt);
  for (const id of ["receipt-description", "receipt-state", "receipt-raw"]) byId(id).hidden = !receipt;
  byId("receipt-values").replaceChildren();
  byId("receipt-json").textContent = "";
  if (receipt) {
    byId("receipt-description").textContent = t(receipt.description_key);
    byId("receipt-state").textContent = t("receipt.state", {status: t(`receipt.status.${receipt.status}`)});
    renderFacts(byId("receipt-values"), receipt.fields.map((field) => [t(field.label_key), field.value]));
    byId("receipt-json").textContent = JSON.stringify(receipt.raw, null, 2);
  }
  byId("guarantee-proves").textContent = t(`guarantees.${state.adapter}.proves`);
  byId("guarantee-does-not-prove").textContent = t(`guarantees.${state.adapter}.doesNotProve`);
  const scooter = state.adapter === "scootercoin";
  byId("scootercoin-controls").hidden = !scooter;
  if (scooter) {
    const online = state.service_running && !busy;
    byId("mine-button").disabled = !online || !state.object;
    byId("reorganise-button").disabled = !online || !state.object || !state.last_receipt?.details?.block_hash;
  }
}

function renderSql(sql) {
  const events = sql.events ?? [];
  byId("sql-object-button").disabled = busy || Boolean(sql.object_id);
  byId("sql-transfer-button").disabled = busy || events.length !== 1 || Boolean(sql.batch) || sql.tampered;
  byId("sql-anchor-button").disabled = busy || events.length !== 2 || Boolean(sql.batch) || sql.tampered;
  byId("sql-export-button").disabled = busy || !sql.batch || sql.tampered;
  byId("sql-tamper-button").disabled = busy || !sql.proof_available || sql.tampered;
  byId("sql-original-button").disabled = busy || !sql.proof_available;
  byId("sql-download-link").hidden = !sql.proof_available;
  byId("sql-trust-link").hidden = !sql.proof_available;
  byId("sql-download-link").href = "/demo/api/sql-anchor/proof/original";
  byId("sql-trust-link").href = "/demo/api/sql-anchor/trust-archive";
  byId("sql-tampered-download-link").hidden = !sql.tampered;
  byId("sql-tampered-download-link").href = "/demo/api/sql-anchor/proof/tampered";

  if (!events.length) {
    byId("sql-event-log").replaceChildren(node("p", t("sql.noEvents")));
  } else {
    const table = node("table", undefined, "sql-batch-table");
    const header = node("tr");
    for (const key of ["sql.registerSequence", "sql.eventSequence", "sql.operation", "sql.eventHash", "sql.recipient"]) {
      header.append(node("th", t(key)));
    }
    const head = node("thead");
    head.append(header);
    table.append(head);
    const body = node("tbody");
    for (const event of events) {
      const row = node("tr");
      const operation = event.operation === "issue" ? t("timeline.issue") : t("timeline.transfer");
      const recipient = event.recipient ? identityLabel(event.recipient) : "—";
      for (const value of [event.register_sequence, event.sequence, operation, event.event_hash, recipient]) {
        row.append(node("td", value));
      }
      body.append(row);
      const status = node("tr");
      const cell = node("td", t(event.hash_valid ? "sql.hashValid" : "sql.hashInvalid"), event.hash_valid ? "success-text" : "error-text");
      cell.colSpan = 5;
      status.append(cell);
      body.append(status);
    }
    table.append(body);
    byId("sql-event-log").replaceChildren(table);
  }

  const container = byId("sql-batch-details");
  if (!sql.batch) {
    container.replaceChildren(node("p", t("sql.noBatch")));
    return;
  }
  renderFacts(container, [
    [t("sql.batchId"), sql.batch.batch_id],
    [t("sql.range"), `${sql.batch.first_register_sequence}–${sql.batch.last_register_sequence}`],
    [t("sql.eventCount"), sql.batch.event_count],
    [t("sql.merkleRoot"), sql.batch.merkle_root],
    [t("sql.transaction"), sql.batch.transaction_id],
    [t("sql.blockHash"), sql.batch.block_hash],
    [t("sql.blockHeight"), sql.batch.block_height],
    [t("sql.depth"), sql.batch.confirmation_depth],
  ]);
  const branches = node("p", t("sql.receiptBranches") + ": " + sql.batch.receipts.map((receipt) =>
    `${receipt.sequence}: ${receipt.batch_merkle_branch.length}`).join(", "), "small");
  container.append(branches);
}

function render(state) {
  currentState = state;
  renderAdapter(state);
  renderRegister(state);
  renderObject(state);
  renderTimeline(state);
  renderIdentities(state);
  renderReceipt(state);
  renderSql(state.sql_anchoring);
  const historyLength = state.history?.length ?? 0;
  const online = state.service_running && !busy;
  const final = state.head?.receipt_status === "final";
  byId("issue-button").disabled = !online || Boolean(state.object);
  byId("transfer-button").disabled = !online || !final || historyLength !== 1 || state.head?.state !== "active";
  byId("export-button").disabled = !online || !final || !state.object;
  byId("offline-button").disabled = busy || !state.proof || !state.service_running;
  byId("tamper-button").disabled = busy || !state.proof;
  byId("original-verify-button").disabled = busy || !state.proof;
  byId("race-button").disabled = busy || (state.service_running
    ? !final || historyLength !== 2 || state.head?.state !== "active"
    : !state.proof);
  byId("revoke-button").disabled = !online || !final || !state.object || state.head?.state === "revoked";
  byId("reset-button").disabled = busy;
  const download = byId("download-link");
  download.hidden = !state.proof;
  if (state.proof) download.href = "/demo/api/proof/original";
  const tampered = byId("tampered-download-link");
  tampered.href = "/demo/api/proof/tampered";
  tampered.hidden = !tamperedAvailable;
}

function applyAction(action) {
  render(action.state);
  return action.result;
}

function renderResult(id) {
  const target = byId(id);
  const view = resultViews.get(id);
  target.className = "step-result";
  target.replaceChildren(view ? view() : "");
}

function setResult(id, renderer, focus = true) {
  resultViews.set(id, renderer);
  renderResult(id);
  if (focus) byId(id).focus({preventScroll: true});
}

function clearResult(id) {
  resultViews.delete(id);
  renderResult(id);
}

function renderGlobal() {
  const target = byId("global-status");
  if (!globalView) {
    target.className = "";
    target.replaceChildren();
    return;
  }
  if (globalView.kind === "reset") {
    target.className = "success-text";
    target.textContent = t("result.reset");
    return;
  }
  if (globalView.kind === "simulator") {
    target.className = "success-text";
    target.textContent = t(globalView.operation === "mine" ? "result.mined" : "result.reorganised", {
      status: t(`receipt.status.${currentState.receipt.status}`),
    });
    return;
  }
  target.className = "error-banner";
  target.replaceChildren(node("p", `${globalView.code}: ${errorMessage(globalView.code)}`));
  if (globalView.details) {
    const details = node("details");
    details.append(node("summary", t("technical.show")), node("pre", JSON.stringify(globalView.details, null, 2)));
    target.append(details);
  }
}

function showError(error) {
  globalView = {kind: "error", code: error?.code ?? "internal", details: error?.details ?? null};
  renderGlobal();
}

function renderStaticText() {
  document.documentElement.lang = currentLanguage;
  document.title = t("document.title");
  for (const element of document.querySelectorAll("[data-i18n]")) {
    element.textContent = t(element.dataset.i18n);
  }
  for (const element of document.querySelectorAll("[data-i18n-aria-label]")) {
    element.setAttribute("aria-label", t(element.dataset.i18nAriaLabel));
  }
  for (const button of document.querySelectorAll("[data-language]")) {
    button.setAttribute("aria-pressed", String(button.dataset.language === currentLanguage));
  }
}

function renderLanguage() {
  renderStaticText();
  if (currentState) render(currentState);
  for (const id of resultViews.keys()) renderResult(id);
  for (const step of technicalViews.keys()) renderTechnical(step);
  renderGlobal();
}

function setLanguage(language, announce = false) {
  currentLanguage = language;
  storeLanguage(language);
  renderLanguage();
  if (announce) byId("language-status").textContent = t("language.switched");
}

async function run(action) {
  if (busy) return;
  busy = true;
  globalView = null;
  renderGlobal();
  if (currentState) render(currentState);
  try {
    await action();
  } catch (error) {
    showError(error);
  } finally {
    busy = false;
    if (currentState) render(currentState);
  }
}

byId("issue-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/issue");
  const result = applyAction(body);
  showTechnical(1, body.technical);
  setResult("issue-result", () => node("p", t("result.issue", {
    status: result.status,
    objectId: body.state.object_id,
    adapter: body.state.register.adapter,
    sequence: result.sequence,
  }), "success-text"));
}));

byId("transfer-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/transfer");
  const result = applyAction(body);
  showTechnical(2, body.technical);
  setResult("transfer-result", () => {
    const wrapper = node("div");
    wrapper.append(
      node("p", t("result.transfer", {status: result.transfer.status, sequence: result.transfer.sequence}), "success-text"),
      node("p", t("result.oldOwner", {code: result.old_owner_attempt.code}), "error-text"),
    );
    return wrapper;
  });
}));

byId("export-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/export");
  const result = applyAction(body);
  showTechnical(3, [...body.technical, {
    verifier: "Vdo.Cli VdoCliApplication.Run",
    request: {proof: "original"},
    response: result.verification,
  }]);
  setResult("export-result", () => node("p", t("result.export", {
    format: result.proof.format,
    count: result.proof.history.length,
  }), "success-text"));
  setResult("offline-result", () => verificationContent(result.verification), false);
  tamperedAvailable = false;
  clearResult("tamper-result");
  clearResult("original-result");
  render(currentState);
}));

byId("offline-button").addEventListener("click", () => run(async () => {
  const {body: result, response} = await post("/demo/api/verify", {proof: "original", stop_service: true});
  await refresh();
  setResult("offline-result", () => verificationContent(result, [
    {key: "result.offlineStopped", className: "success-text"},
  ]));
  showVerificationTechnical(3, {proof: "original", stop_service: true}, result, response);
}));

byId("tamper-button").addEventListener("click", () => run(async () => {
  const {body: result, response} = await post("/demo/api/tamper");
  const exitCode = response.headers.get("X-Vdo-Verifier-Exit-Code");
  setResult("tamper-result", () => verificationContent(result, [
    {key: "result.tampered", parameters: {exitCode}, className: "error-text"},
  ]));
  showVerificationTechnical(4, {proof: "tampered"}, result, response);
  tamperedAvailable = true;
  render(currentState);
}));

byId("original-verify-button").addEventListener("click", () => run(async () => {
  const {body: result, response} = await post("/demo/api/verify", {proof: "original", stop_service: false});
  setResult("original-result", () => verificationContent(result, [
    {key: "result.original", className: "success-text"},
  ]));
  showVerificationTechnical(4, {proof: "original", stop_service: false}, result, response);
}));

byId("race-button").addEventListener("click", () => run(async () => {
  const preparation = [];
  const wasStopped = !currentState.service_running;
  if (wasStopped) {
    tamperedAvailable = false;
    const reset = await post("/demo/api/reset");
    applyAction(reset.body);
    const issued = await post("/demo/api/issue");
    applyAction(issued.body);
    preparation.push(...issued.body.technical);
    const transferred = await post("/demo/api/transfer");
    applyAction(transferred.body);
    preparation.push(...transferred.body.technical);
  }
  const {body} = await post("/demo/api/race");
  const result = applyAction(body);
  showTechnical(5, [...preparation, ...body.technical]);
  setResult("race-result", () => {
    const list = node("ul");
    if (wasStopped) list.append(node("li", t("result.raceReset")));
    for (const attempt of result.attempts) {
      const won = attempt.status === 201;
      list.append(node("li", t(won ? "result.raceWinner" : "result.raceLoser", {
        recipient: attempt.recipient,
        status: attempt.body.status,
        sequence: attempt.body.sequence,
        code: attempt.body.code,
      }), won ? "success-text" : "error-text"));
    }
    list.append(node("li", t("result.raceHead", {
      sequence: body.state.head.sequence,
      owner: identityLabel(body.state.head.owner.key_id),
    }), "success-text"));
    return list;
  });
}));

byId("revoke-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/revoke");
  const result = applyAction(body);
  showTechnical("revoke", body.technical);
  setResult("revoke-result", () => {
    const wrapper = node("div");
    wrapper.append(
      node("p", t("result.revoke", {status: result.revocation.status, state: body.state.head.state}), "success-text"),
      node("p", t("result.revokeTransfer", {code: result.transfer_attempt.code}), "error-text"),
      node("p", t("result.revokeWarning", {state: result.proof.head.state}), "warning"),
    );
    return wrapper;
  });
  setResult("offline-result", () => verificationContent(result.verification), false);
}));

function showSqlTechnical(path, body) {
  showTechnical("sql", {action: path, result: body.result, state: body.state.sql_anchoring});
}

byId("sql-object-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/sql-anchor/object");
  const result = applyAction(body);
  showSqlTechnical("/demo/api/sql-anchor/object", body);
  setResult("sql-object-result", () => node("p", t("sql.objectCreated", {
    objectId: result.object_id,
    eventHash: result.event_hash,
    registerSequence: result.register_sequence,
  }), "success-text"));
}));

byId("sql-transfer-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/sql-anchor/transfer");
  const result = applyAction(body);
  showSqlTechnical("/demo/api/sql-anchor/transfer", body);
  setResult("sql-transfer-result", () => node("p", t("sql.transferAppended", {
    sequence: result.sequence,
    registerSequence: result.register_sequence,
  }), "success-text"));
}));

byId("sql-anchor-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/sql-anchor/anchor");
  const result = applyAction(body);
  showSqlTechnical("/demo/api/sql-anchor/anchor", body);
  setResult("sql-anchor-result", () => node("p", t("sql.batchAnchored", {
    batchId: result.batch_id,
    merkleRoot: result.merkle_root,
    transactionId: result.transaction_id,
  }), "success-text"));
}));

byId("sql-export-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/sql-anchor/export");
  const result = applyAction(body);
  showSqlTechnical("/demo/api/sql-anchor/export", body);
  setResult("sql-export-result", () => {
    const wrapper = node("div");
    wrapper.append(node("p", t("sql.exported", {
      receiptCount: result.proof.receipts.length,
      anchorCount: result.verification.anchor_checks.length,
    }), "success-text"));
    wrapper.append(verificationContent(result.verification));
    return wrapper;
  });
  clearResult("sql-tamper-result");
  clearResult("sql-original-result");
}));

byId("sql-tamper-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/sql-anchor/tamper");
  const result = applyAction(body);
  showSqlTechnical("/demo/api/sql-anchor/tamper", body);
  setResult("sql-tamper-result", () => {
    const wrapper = node("div");
    wrapper.append(node("p", t("sql.tampered", {exitCode: result.exit_code}), "error-text"));
    wrapper.append(verificationContent(result.verification));
    const link = node("a", t("sql.threatLink"), "threat-link");
    link.href = result.threat_url;
    link.target = "_blank";
    link.rel = "noopener";
    wrapper.append(link);
    return wrapper;
  });
}));

byId("sql-original-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/sql-anchor/verify-original");
  const result = applyAction(body);
  showSqlTechnical("/demo/api/sql-anchor/verify-original", body);
  setResult("sql-original-result", () => {
    const wrapper = node("div");
    wrapper.append(node("p", t("sql.original"), "success-text"));
    wrapper.append(verificationContent(result.verification));
    return wrapper;
  });
}));

function clearSessionViews() {
  for (const id of ["issue-result", "transfer-result", "export-result", "offline-result", "tamper-result", "original-result", "race-result", "revoke-result", "sql-object-result", "sql-transfer-result", "sql-anchor-result", "sql-export-result", "sql-tamper-result", "sql-original-result"]) {
    clearResult(id);
  }
  for (const id of ["1", "2", "3", "4", "5", "revoke", "sql"]) technicalViews.delete(id);
  for (const id of ["1", "2", "3", "4", "5", "revoke", "sql"]) renderTechnical(id);
  tamperedAvailable = false;
}

byId("reset-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/reset");
  applyAction(body);
  clearSessionViews();
  globalView = {kind: "reset"};
  renderGlobal();
  render(currentState);
}));

byId("adapter-select").addEventListener("change", () => {
  const adapter = byId("adapter-select").value;
  run(async () => {
    const {body} = await post("/demo/api/adapter", {adapter});
    applyAction(body);
    clearSessionViews();
    globalView = {kind: "reset"};
    renderGlobal();
    render(currentState);
  });
});

byId("mine-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/scootercoin/mine");
  applyAction(body);
  globalView = {kind: "simulator", operation: "mine"};
  renderGlobal();
  render(currentState);
}));

byId("reorganise-button").addEventListener("click", () => run(async () => {
  const {body} = await post("/demo/api/scootercoin/reorganise");
  applyAction(body);
  globalView = {kind: "simulator", operation: "reorganise"};
  renderGlobal();
  render(currentState);
}));

for (const button of document.querySelectorAll("[data-language]")) {
  button.addEventListener("click", () => setLanguage(button.dataset.language, true));
}

async function refresh() {
  const {body} = await api("/demo/api/state");
  render(body);
}

setLanguage(chooseInitialLanguage({
  queryLanguage: new URLSearchParams(window.location.search).get("lang"),
  storedLanguage: readStoredLanguage(),
  preferredLanguages: navigator.languages?.length ? navigator.languages : [navigator.language],
}));
refresh().catch(showError);
