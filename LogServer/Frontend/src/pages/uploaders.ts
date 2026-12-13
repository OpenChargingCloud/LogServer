import { api, type Uploader, type UploaderSSHKey, type UploadersChanged } from '../api/client';
import { auth } from '../auth';
import type { Page } from '@node/router';
import { mayButNot, reloadButton, shell } from '@node/shell';
import { copyText, errorMessage, field, formatSince, formatTimestamp, whileSaving } from '@node/ui';
import { anyFormTypedSinceDrawn, unsaved } from '@node/unsaved';
import { html, nothing, render, repeat, type TemplateResult } from '@node/view';

/**
 * The accounts files are uploaded under: accounts of the node in the
 * uploader role, one a charging station as a rule - made here with a
 * password made up for them and shown once, given a new one, and taken away.
 *
 * An uploader taken away keeps its account and what it uploaded; it may only
 * upload no more. Its SSH keys, for SFTP without a password, are given to it
 * as to any account - with 'sshKeys' at the command line.
 */
export const uploadersPage: Page = {

    title: 'Uploaders',

    render({ root }) {

        const content = shell(root, {
            active:    '/logServer/uploaders',
            title:     'Uploaders',
            subtitle:  'the accounts charging stations upload under.',
            actions:   reloadButton(() => load())
        });

        render(content, html`<div class="loading">Loading ...</div>`);

        const mayChange = auth.can('uploaders', 'edit');

        let cancelled = false;
        let current: Uploader[] | null = null;
        let expandedKeys     = new Set<string>();
        let expandedStations = new Set<string>();

        /** The password just made, shown until the page is drawn anew from the node. */
        let shown: { uploader: string; password: string } | null = null;


        function draw(): void {

            if (current === null)
                return;

            render(content, html`

                ${mayChange ? nothing : html`
                    <div class="notice">
                        ${mayButNot('look at the uploaders', 'make or change them')}
                    </div>
                `}

                <div class="cards stacked">
                    ${shown !== null ? passwordCard(shown.uploader, shown.password) : nothing}
                    ${uploadersCard(current)}
                    ${addCard()}
                </div>

            `);

        }


        /** The password just made: shown this once, and never again. */
        function passwordCard(Uploader: string, Password: string): TemplateResult {

            return html`
                <section class="card" id="password-card">

                    <h2><i class="fa-solid fa-key"></i> The password of ${Uploader}</h2>

                    <p class="hint">
                        Shown this once: the log server keeps only what checks it. Give it to the charging station now -
                        as the credentials of the upload URL, or of SFTP.
                    </p>

                    <div class="password-shown">
                        <code id="password">${Password}</code>
                        <button type="button" class="btn small" id="copy-password"
                                @click=${(event: Event) => void copied(event, Password)}>Copy</button>
                        <button type="button" class="btn small" id="hide-password"
                                @click=${() => { shown = null; draw(); }}>Done</button>
                    </div>

                </section>
            `;

        }


        async function copied(Event: Event, Password: string): Promise<void> {
            const button = Event.currentTarget as HTMLButtonElement;
            button.textContent = await copyText(Password);
        }


        function uploadersCard(Uploaders: Uploader[]): TemplateResult {

            return html`
                <section class="card" id="uploaders">

                    <h2><i class="fa-solid fa-charging-station"></i> Uploaders <span class="chip">${Uploaders.length}</span></h2>

                    ${Uploaders.length === 0
                          ? html`<p class="hint" id="no-uploaders">None yet: nobody may upload. Make one below - one a charging station, named as the station is.</p>`
                          : html`
                              <div class="table-scroll">
                                  <table class="records uploaders">
                                      <thead>
                                          <tr><th>Name</th><th>Called</th><th>Stations</th><th class="right">SSH keys</th><th class="right">Uploads</th><th>Last upload</th><th></th></tr>
                                      </thead>
                                      <tbody>
                                          ${repeat(Uploaders, uploader => uploader.id, uploader => uploaderRows(uploader))}
                                      </tbody>
                                  </table>
                              </div>
                          `}

                    <div class="form-actions">
                        <span id="uploaders-note"  class="form-notice" role="status"></span>
                        <span id="uploaders-error" class="form-error"  role="alert"></span>
                    </div>

                </section>
            `;

        }


        function stationScopeOf(Uploader: Uploader): 'own' | 'selected' | 'any' {
            if (Uploader.anyStation === true)
                return 'any';
            if ((Uploader.allowedStations?.length ?? 0) > 0)
                return 'selected';
            return 'own';
        }


        function parseStationsList(Text: string): string[] {
            return Text.split(/[\s,;]+/).map(s => s.trim()).filter(s => s.length > 0);
        }


        function uploaderRows(Uploader: Uploader): TemplateResult {

            const keys          = Uploader.sshKeys ?? [];
            const keysOpen      = expandedKeys.has(Uploader.id);
            const stationsOpen  = expandedStations.has(Uploader.id);
            const scope         = stationScopeOf(Uploader);
            const allowed       = Uploader.allowedStations ?? [];
            const scopeLabel    = scope === 'any'
                                      ? 'any station'
                                      : scope === 'selected'
                                            ? allowed.join(', ')
                                            : 'own station';
            const scopeIcon     = scope === 'any'
                                      ? 'fa-globe'
                                      : scope === 'selected'
                                            ? 'fa-list-check'
                                            : 'fa-lock';

            return html`
                <tr data-uploader="${Uploader.id}">
                    <td><code>${Uploader.id}</code> ${Uploader.disabled ? html`<span class="chip bad">paused</span>` : nothing}</td>
                    <td>${Uploader.name !== Uploader.id ? Uploader.name : ''}</td>
                    <td>
                        <button type="button" class="btn small ${stationsOpen ? 'active' : ''}" data-stations="${Uploader.id}"
                                @click=${() => toggleStations(Uploader.id)}>
                            <i class="fa-solid ${scopeIcon}"></i> ${scopeLabel}
                        </button>
                    </td>
                    <td class="right">
                        <button type="button" class="btn small ${keysOpen ? 'active' : ''}" data-keys="${Uploader.id}"
                                @click=${() => toggleKeys(Uploader.id)}>
                            <i class="fa-solid fa-key"></i> ${keys.length}
                        </button>
                    </td>
                    <td class="right">
                        ${Uploader.uploads > 0
                              ? html`<a href="logServer/uploads?uploader=${encodeURIComponent(Uploader.id)}">${Uploader.uploads}</a>`
                              : '0'}
                    </td>
                    <td>${Uploader.lastUpload !== null
                              ? html`${formatTimestamp(Uploader.lastUpload)} <span class="muted">${formatSince(Uploader.lastUpload)}</span>`
                              : html`<span class="muted">never</span>`}</td>
                    <td class="record-actions">
                        ${Uploader.disabled
                              ? html`<button type="button" class="btn small primary" data-enable="${Uploader.id}" ?disabled=${!mayChange}
                                             @click=${() => void setDisabled(Uploader, false)}>Enable</button>`
                              : html`<button type="button" class="btn small" data-disable="${Uploader.id}" ?disabled=${!mayChange}
                                             @click=${() => void setDisabled(Uploader, true)}>Pause</button>`}
                        <button type="button" class="btn small" data-password="${Uploader.id}" ?disabled=${!mayChange}
                                @click=${() => void newPassword(Uploader)}>New password</button>
                        <button type="button" class="btn small danger" data-remove="${Uploader.id}" ?disabled=${!mayChange}
                                @click=${() => void remove(Uploader)}>Remove</button>
                    </td>
                </tr>
                ${stationsOpen ? stationsRow(Uploader)      : nothing}
                ${keysOpen     ? sshKeysRow(Uploader, keys) : nothing}
            `;

        }


        function stationsRow(Uploader: Uploader): TemplateResult {

            const scope    = stationScopeOf(Uploader);
            const allowed  = (Uploader.allowedStations ?? []).join(', ');

            return html`
                <tr class="uploader-stations" data-station-scope="${Uploader.id}">
                    <td colspan="7">
                        <div class="ssh-keys-panel">
                            <strong>Charging-station binding of <code>${Uploader.id}</code></strong>
                            <span class="muted">enforced on HTTP PUT, mTLS and SFTP uploads</span>

                            <form id="stations-${Uploader.id}" class="form-stack station-scope-form"
                                  @submit=${(event: SubmitEvent) => onSaveStations(event, Uploader)}>
                                <div class="station-scope-controls">
                                    <label>Permitted charging stations
                                        <select name="scope" ?disabled=${!mayChange}>
                                            <option value="own"      ?selected=${scope === 'own'}>Its own charging station (${Uploader.id}) only</option>
                                            <option value="selected" ?selected=${scope === 'selected'}>Specific charging stations</option>
                                            <option value="any"      ?selected=${scope === 'any'}>Any charging station (multi-station back end)</option>
                                        </select>
                                    </label>
                                    <label>Charging station IDs (for "Specific charging stations")
                                        <input type="text" name="allowedStations" autocomplete="off" spellcheck="false"
                                               placeholder="CS001, CS002"
                                               .defaultValue=${allowed}
                                               ?disabled=${!mayChange} />
                                    </label>
                                </div>
                                <div class="form-actions">
                                    <button type="submit" class="btn small primary" ?disabled=${!mayChange}>Save station binding</button>
                                </div>
                            </form>
                        </div>
                    </td>
                </tr>
            `;

        }


        function sshKeysRow(Uploader: Uploader, Keys: UploaderSSHKey[]): TemplateResult {

            return html`
                <tr class="uploader-keys" data-ssh-keys="${Uploader.id}">
                    <td colspan="7">
                        <div class="ssh-keys-panel">
                            <strong>SSH public keys of <code>${Uploader.id}</code></strong>
                            <span class="muted">for SFTP uploads without enabling SSH passwords</span>

                            ${Keys.length === 0
                                  ? html`<p class="hint">No SSH public key is authorized for <code>${Uploader.id}</code> yet.</p>`
                                  : html`
                                      <div class="table-scroll">
                                          <table class="records ssh-keys">
                                              <thead>
                                                  <tr><th>Fingerprint</th><th>Type</th><th>Label / comment</th><th>Added</th><th></th></tr>
                                              </thead>
                                              <tbody>
                                                  ${repeat(Keys, key => key.fingerprint, key => html`
                                                      <tr data-ssh-key="${key.fingerprint}">
                                                          <td><code>${key.fingerprint}</code></td>
                                                          <td><code>${key.algorithm}</code></td>
                                                          <td>${key.label ?? (key.comment || '-')}</td>
                                                          <td>${formatTimestamp(key.created)}${key.createdBy ? html` <span class="muted">by ${key.createdBy}</span>` : nothing}</td>
                                                          <td class="record-actions">
                                                              <button type="button" class="btn small danger"
                                                                      data-remove-key="${key.fingerprint}"
                                                                      ?disabled=${!mayChange}
                                                                      @click=${() => void removeSSHKey(Uploader, key.fingerprint)}>Remove</button>
                                                          </td>
                                                      </tr>
                                                  `)}
                                              </tbody>
                                          </table>
                                      </div>
                                  `}

                            <form id="add-ssh-key-${Uploader.id}" class="form-stack ssh-key-form"
                                  @submit=${(event: SubmitEvent) => onAddSSHKey(event, Uploader)}>
                                <label>New SSH public key (OpenSSH <code>.pub</code> or PuTTY public key)
                                    <textarea name="key" rows="2" required spellcheck="false"
                                              placeholder="ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAA... CS001"
                                              ?disabled=${!mayChange}></textarea>
                                </label>
                                <div class="ssh-key-actions">
                                    <input type="text" name="label" autocomplete="off"
                                           placeholder="Optional label (e.g. station modem 2026)"
                                           ?disabled=${!mayChange} />
                                    <button type="submit" class="btn small primary" ?disabled=${!mayChange}>Authorize SSH key</button>
                                </div>
                            </form>
                        </div>
                    </td>
                </tr>
            `;

        }


        function toggleKeys(UploaderId: string): void {
            if (expandedKeys.has(UploaderId))
                expandedKeys.delete(UploaderId);
            else
                expandedKeys.add(UploaderId);
            draw();
        }


        function toggleStations(UploaderId: string): void {
            if (expandedStations.has(UploaderId))
                expandedStations.delete(UploaderId);
            else
                expandedStations.add(UploaderId);
            draw();
        }


        /** The form of a new uploader: the name it signs in with, and what it is called. */
        function addCard(): TemplateResult {

            return html`
                <section class="card" id="add-uploader-card">

                    <h2><i class="fa-solid fa-plus"></i> A new uploader</h2>

                    <form id="add-uploader" class="form-stack" @submit=${onAdd}>

                        <label>Name
                            <input type="text" name="id" required autocomplete="off" spellcheck="false"
                                   pattern="[A-Za-z0-9._\\-]+" maxlength="64"
                                   placeholder="CS001" ?disabled=${!mayChange} />
                            <span class="hint">
                                What it signs in with - as a rule the charging station's name, since over SFTP the station
                                is the uploader. Letters, digits, '.', '-' and '_'.
                            </span>
                        </label>

                        <label>Called
                            <input type="text" name="name" autocomplete="off"
                                   placeholder="Charging station in the yard" ?disabled=${!mayChange} />
                            <span class="hint">What it is, for whoever reads the list; its name where empty.</span>
                        </label>

                        <label>Permitted charging stations
                            <select name="scope" ?disabled=${!mayChange}>
                                <option value="own" selected>Its own charging station only (secure default)</option>
                                <option value="selected">Specific charging stations</option>
                                <option value="any">Any charging station (multi-station back end)</option>
                            </select>
                            <span class="hint">
                                By default an uploader is pinned to its own station ID on HTTP, mTLS and SFTP so one charger cannot upload into another's folder.
                            </span>
                        </label>

                        <label>Allowed charging station IDs (optional, for "Specific charging stations")
                            <input type="text" name="allowedStations" autocomplete="off" spellcheck="false"
                                   placeholder="CS001, CS002" ?disabled=${!mayChange} />
                        </label>

                        <label>SSH public key (optional)
                            <textarea name="sshKey" rows="2" spellcheck="false"
                                      placeholder="ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAA... (for SFTP without SSH passwords)"
                                      ?disabled=${!mayChange}></textarea>
                            <span class="hint">OpenSSH <code>.pub</code> line or PuTTY public key; more keys can be added later.</span>
                        </label>

                        <div class="form-actions">
                            <button type="submit" class="btn primary" ?disabled=${!mayChange}>Make the uploader</button>
                            <span id="add-uploader-note"  class="form-notice" role="status"></span>
                            <span id="add-uploader-error" class="form-error"  role="alert"></span>
                        </div>

                    </form>

                </section>
            `;

        }


        function onAdd(event: SubmitEvent): void {

            event.preventDefault();

            const form      = event.currentTarget as HTMLFormElement;
            const id        = field(form, 'id');
            const name      = field(form, 'name');
            const sshKey    = field(form, 'sshKey');
            const scope     = field(form, 'scope') || 'own';
            const stations  = parseStationsList(field(form, 'allowedStations'));

            if (scope === 'selected' && stations.length === 0) {
                const error = content.querySelector<HTMLElement>('#add-uploader-error');
                if (error !== null)
                    error.textContent = 'List at least one charging station ID, or choose "Its own charging station only".';
                return;
            }

            const options = scope === 'any'
                                ? { anyStation: true }
                                : scope === 'selected'
                                      ? { allowedStations: stations }
                                      : undefined;

            void change(() => api.logServer.addUploader(id, name, sshKey, options), '#add-uploader', form);

        }


        function onSaveStations(event: SubmitEvent, Uploader: Uploader): void {

            event.preventDefault();

            const form      = event.currentTarget as HTMLFormElement;
            const scope     = field(form, 'scope') || 'own';
            const stations  = parseStationsList(field(form, 'allowedStations'));

            if (scope === 'selected' && stations.length === 0) {
                const error = content.querySelector<HTMLElement>('#uploaders-error');
                if (error !== null)
                    error.textContent = 'List at least one charging station ID, or choose "Its own charging station" / "Any charging station".';
                return;
            }

            void change(
                () => api.logServer.setUploaderStations(Uploader.id, {
                    anyStation:      scope === 'any',
                    allowedStations: scope === 'selected' ? stations : []
                }),
                '#uploaders'
            );

        }


        function onAddSSHKey(event: SubmitEvent, Uploader: Uploader): void {

            event.preventDefault();

            const form   = event.currentTarget as HTMLFormElement;
            const key    = field(form, 'key');
            const label  = field(form, 'label');

            void change(() => api.logServer.addUploaderSSHKey(Uploader.id, key, label), '#uploaders', form);

        }


        function removeSSHKey(Uploader: Uploader, Fingerprint: string): Promise<void> {

            if (!confirm(`Remove SSH key ${Fingerprint} from ${Uploader.id}? It will no longer open SFTP.`))
                return Promise.resolve();

            return change(() => api.logServer.removeUploaderSSHKey(Uploader.id, Fingerprint), '#uploaders');

        }


        function setDisabled(Uploader: Uploader, Disabled: boolean): Promise<void> {

            return change(
                () => Disabled
                          ? api.logServer.disableUploader(Uploader.id)
                          : api.logServer.enableUploader(Uploader.id),
                '#uploaders'
            );

        }


        function newPassword(Uploader: Uploader): Promise<void> {

            if (!confirm(`Give ${Uploader.id} a new password? The one it has opens nothing from then on - the charging station has to be told the new one.`))
                return Promise.resolve();

            return change(() => api.logServer.newPassword(Uploader.id), '#uploaders');

        }


        function remove(Uploader: Uploader): Promise<void> {

            if (!confirm(`Take ${Uploader.id} away? It may upload no more. What it uploaded is kept.`))
                return Promise.resolve();

            return change(() => api.logServer.removeUploader(Uploader.id), '#uploaders');

        }


        /**
         * Send a change, and draw the uploaders the node has then: what it
         * made of it, not what was sent - with the password it made, once.
         */
        async function change(Send:  () => Promise<UploadersChanged>,
                              From:  '#add-uploader' | '#uploaders',
                              Form:  HTMLFormElement | null = null): Promise<void> {

            const note   = content.querySelector<HTMLElement>(`${From}-note`);
            const error  = content.querySelector<HTMLElement>(`${From}-error`);

            for (const line of content.querySelectorAll<HTMLElement>('.form-notice, .form-error'))
                line.textContent = '';

            try
            {

                const changed = await whileSaving(content, note, Send);

                current  = changed.uploaders;
                shown    = changed.password !== null && changed.uploader !== null
                               ? { uploader: changed.uploader, password: changed.password }
                               : null;

                draw();
                Form?.reset();

                const said = content.querySelector<HTMLElement>(`${From}-note`);

                if (said !== null)
                    said.textContent = changed.said;

            }
            catch (problem)
            {
                if (error !== null)
                    error.textContent = errorMessage(problem);
            }

        }


        async function load(): Promise<void> {

            try
            {

                const loaded = await api.logServer.uploaders();

                if (cancelled)
                    return;

                current  = loaded;
                shown    = null;

                // Loaded anew - Reload - is what the node has, the form too.
                draw();
                content.querySelector<HTMLFormElement>('#add-uploader')?.reset();

            }
            catch (problem)
            {
                if (!cancelled)
                    render(content, html`
                        <div class="error-box">The uploaders could not be loaded: ${errorMessage(problem)}</div>
                    `);
            }

        }

        const release = unsaved.heldBy(() => anyFormTypedSinceDrawn(content));

        void load();

        return () => { cancelled = true; release(); };

    }

};
