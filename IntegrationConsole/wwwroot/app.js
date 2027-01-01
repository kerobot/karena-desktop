(() => {
  const apiTokenDialog = document.querySelector("#auth-dialog");
  const authForm = document.querySelector("#auth-form");
  const tokenInput = document.querySelector("#token");
  const resetMemory = document.querySelector("#reset-memory");
  const authButton = authForm.querySelector("button");
  const authError = document.querySelector("#auth-error");
  const room = document.querySelector("#room");
  const character = document.querySelector("#character");
  const placeholder = document.querySelector("#placeholder");
  const messages = document.querySelector("#messages");
  const chatForm = document.querySelector("#chat-form");
  const messageInput = document.querySelector("#message");
  const sendButton = document.querySelector("#send");
  const audioLabel = document.querySelector("#audio-label");
  const audioDot = document.querySelector("#audio-dot");
  const images = new Map();
  let token = "";
  let authenticated = false;
  let expression = "happy";
  let speaking = false;
  let statusPending = false;
  let blinkTimer;

  apiTokenDialog.showModal();
  apiTokenDialog.addEventListener("cancel", event => event.preventDefault());
  tokenInput.focus();

  authForm.addEventListener("submit", async event => {
    event.preventDefault();
    if (authButton.disabled) return;
    const enteredToken = tokenInput.value.trim();
    if (!enteredToken) return;
    if (resetMemory.checked && !window.confirm("記憶を退避してリセットします。キャンセルすると入室しません。よろしいですか？")) return;
    authButton.disabled = true;
    token = enteredToken;
    authError.textContent = "";
    try {
      await request("/status");
      if (resetMemory.checked) {
        await request("/memory/reset", { method: "POST" });
        messages.replaceChildren();
      }
      authenticated = true;
      apiTokenDialog.close();
      tokenInput.value = "";
      loadImage("room.png", room);
      setExpression(expression);
      startBlinking();
      readEvents();
      refreshStatus();
      setInterval(refreshStatus, 200);
    } catch {
      token = "";
      authenticated = false;
      authError.textContent = "入室またはリセットに失敗しました。トークンと IntegrationConsole の状態を確認してください。";
      tokenInput.focus();
    } finally {
      authButton.disabled = false;
    }
  });

  chatForm.addEventListener("submit", async event => {
    event.preventDefault();
    const text = messageInput.value.trim();
    if (!text || !authenticated) return;
    sendButton.disabled = true;
    try {
      await request("/chat", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ text })
      });
      messageInput.value = "";
      messageInput.style.height = "";
    } catch {
      audioLabel.textContent = "送信できません。接続を確認してください。";
    } finally {
      sendButton.disabled = false;
      messageInput.focus();
    }
  });

  messageInput.addEventListener("keydown", event => {
    if (event.key !== "Enter" || !event.ctrlKey || event.isComposing || event.keyCode === 229) return;
    event.preventDefault();
    chatForm.requestSubmit();
  });

  messageInput.addEventListener("input", () => {
    messageInput.style.height = "auto";
    messageInput.style.height = `${Math.min(messageInput.scrollHeight, 110)}px`;
  });

  async function request(path, options = {}) {
    const response = await fetch(path, {
      ...options,
      headers: { ...options.headers, Authorization: "Bearer " + token },
      cache: "no-store"
    });
    if (!response.ok) throw new Error(`Request failed (${response.status})`);
    return response;
  }

  async function loadImage(name, target) {
    try {
      target.src = await getImage(name);
      if (target === character) {
        character.hidden = false;
        placeholder.hidden = true;
      }
    } catch {
      images.delete(name);
      if (target === character) {
        character.hidden = true;
        placeholder.hidden = false;
      }
    }
  }

  function getImage(name) {
    if (!images.has(name)) {
      const promise = request(`/images/${encodeURIComponent(name)}`)
        .then(response => response.blob())
        .then(URL.createObjectURL);
      images.set(name, promise);
    }
    return images.get(name);
  }

  async function setExpression(nextExpression) {
    const selected = ["happy", "blushing", "wateryeyes"].includes(nextExpression) ? nextExpression : "happy";
    if (expression === selected && !character.hidden) return;
    expression = selected;
    try {
      await loadImage(`${expression}.png`, character);
      if (character.hidden) await loadImage("karena.png", character);
    } catch {
      await loadImage("karena.png", character);
    }
  }

  async function refreshStatus() {
    if (statusPending) return;
    statusPending = true;
    try {
      const status = await (await request("/status", { signal: AbortSignal.timeout(1000) })).json();
      document.querySelector("#intimacy").textContent = status.intimacy;
      const level = { normal: 1, shy: 2, warm: 3, maximum: 4 }[status.humidityLevel] ?? Math.max(1, Math.min(4, status.sceneStrength + 1));
      const hearts = document.querySelector("#hearts");
      hearts.textContent = `${"♥".repeat(level)}${"♡".repeat(4 - level)}`;
      hearts.setAttribute("aria-label", `湿度 ${level}/4`);
      speaking = status.isSpeaking;
      character.classList.toggle("speaking", speaking);
      setExpression(status.expression);
      audioLabel.textContent = speaking ? "カレナが発話中" : "聞き取り中";
      audioDot.classList.toggle("active", speaking);
    } catch {
      speaking = false;
      character.classList.remove("speaking");
      audioLabel.textContent = "IntegrationConsole に接続待ち";
      audioDot.classList.remove("active");
    } finally {
      statusPending = false;
    }
  }

  async function readEvents() {
    while (token) {
      try {
        const response = await request("/events");
        const reader = response.body.getReader();
        const decoder = new TextDecoder();
        let pending = "";
        while (token) {
          const { value, done } = await reader.read();
          if (done) break;
          pending += decoder.decode(value, { stream: true });
          const lines = pending.split("\n");
          pending = lines.pop();
          for (const line of lines) {
            if (!line) continue;
            try { addMessage(JSON.parse(line)); } catch { }
          }
        }
      } catch {
        if (token) {
          audioLabel.textContent = "会話イベントに接続待ち";
          await new Promise(resolve => setTimeout(resolve, 2000));
        }
      }
    }
  }

  function addMessage(utterance) {
    const type = utterance.direction;
    if (!["ear", "mouth", "narration"].includes(type) || typeof utterance.text !== "string") return;
    const item = document.createElement("article");
    item.className = `bubble ${type === "ear" ? "kero" : type === "mouth" ? "karena" : "narration"}`;
    if (type !== "narration") {
      const label = document.createElement("span");
      label.className = "bubble-label";
      label.textContent = type === "ear" ? "あなた" : "カレナ";
      item.append(label);
    }
    const content = document.createElement("span");
    content.textContent = type === "mouth"
      ? utterance.text.replace(/<\/?[A-Za-z][A-Za-z0-9_/-]*>/g, "")
      : utterance.text;
    item.append(content);
    messages.append(item);
    while (messages.children.length > 300) messages.firstElementChild.remove();
    messages.scrollTop = messages.scrollHeight;
  }

  function startBlinking() {
    clearTimeout(blinkTimer);
    const blink = async () => {
      const originalSource = character.src;
      try {
        const blinkSource = await getImage("blink.png");
        character.src = blinkSource;
        character.classList.add("blink");
        setTimeout(() => {
          if (originalSource && character.src === blinkSource) character.src = originalSource;
          character.classList.remove("blink");
        }, 140);
      } catch { }
      blinkTimer = setTimeout(blink, 3200 + Math.random() * 2400);
    };
    blinkTimer = setTimeout(blink, 3500);
  }
})();
