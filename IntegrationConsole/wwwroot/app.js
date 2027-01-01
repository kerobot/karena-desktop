(() => {
  const apiTokenDialog = document.querySelector("#auth-dialog");
  const authForm = document.querySelector("#auth-form");
  const tokenInput = document.querySelector("#token");
  const resetMemory = document.querySelector("#reset-memory");
  const authButton = authForm.querySelector("button");
  const authError = document.querySelector("#auth-error");
  const room = document.querySelector("#room");
  const character = document.querySelector("#character");
  const characterNext = document.querySelector("#character-next");
  const placeholder = document.querySelector("#placeholder");
  const messages = document.querySelector("#messages");
  const chatForm = document.querySelector("#chat-form");
  const messageInput = document.querySelector("#message");
  const sendButton = document.querySelector("#send");
  const audioLabel = document.querySelector("#audio-label");
  const audioDot = document.querySelector("#audio-dot");
  const images = new Map();
  const characterLayers = [character, characterNext];
  let token = "";
  let authenticated = false;
  let expression = "happy";
  let displayedExpression = "";
  let renderingExpression = "";
  let activeCharacter = character;
  let transitionTarget = null;
  let renderVersion = 0;
  let blinking = false;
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
      preloadCharacterImages();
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
    } catch { }
  }

  function getImage(name) {
    if (!images.has(name)) {
      const promise = request(`/images/${encodeURIComponent(name)}`)
        .then(response => response.blob())
        .then(URL.createObjectURL)
        .catch(error => {
          images.delete(name);
          throw error;
        });
      images.set(name, promise);
    }
    return images.get(name);
  }

  async function preloadCharacterImages() {
    await Promise.allSettled(["karena", "happy", "blushing", "wateryeyes", "blink"].map(async name => {
      try {
        const image = new Image();
        image.src = await getImage(`${name}.png`);
        await image.decode();
      } catch { }
    }));
  }

  async function setExpression(nextExpression) {
    const selected = ["happy", "blushing", "wateryeyes"].includes(nextExpression) ? nextExpression : "happy";
    expression = selected;
    if (blinking) return;
    if (displayedExpression === selected) {
      if (renderingExpression && renderingExpression !== selected) {
        ++renderVersion;
        renderingExpression = "";
        cancelCharacterTransition();
      }
      return;
    }
    if (renderingExpression === selected) return;
    cancelCharacterTransition();
    const version = ++renderVersion;
    renderingExpression = selected;
    let source;
    try {
      source = await getImage(`${selected}.png`);
    } catch {
      try {
        source = await getImage("karena.png");
      } catch {
        if (version === renderVersion) {
          characterLayers.forEach(layer => { layer.hidden = true; });
          placeholder.hidden = false;
          displayedExpression = "";
          renderingExpression = "";
        }
        return;
      }
    }

    if (version !== renderVersion || blinking) return;
    const target = characterLayers.find(layer => layer !== activeCharacter);
    target.src = source;
    target.hidden = false;
    target.classList.remove("visible");
    try { await target.decode(); } catch { }
    if (version !== renderVersion || blinking) return;

    placeholder.hidden = true;
    if (activeCharacter.hidden) {
      target.classList.add("visible");
      activeCharacter = target;
      displayedExpression = selected;
      renderingExpression = "";
      return;
    }

    target.classList.add("visible");
    transitionTarget = target;
    activeCharacter.classList.remove("visible");
    await new Promise(resolve => setTimeout(resolve, 230));
    if (version !== renderVersion) return;
    activeCharacter.hidden = true;
    activeCharacter = target;
    transitionTarget = null;
    displayedExpression = selected;
    renderingExpression = "";
  }

  function cancelCharacterTransition() {
    if (!transitionTarget) return;
    transitionTarget.classList.remove("visible");
    transitionTarget.hidden = true;
    activeCharacter.classList.add("visible");
    transitionTarget = null;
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
      characterLayers.forEach(layer => layer.classList.toggle("speaking", speaking));
      setExpression(status.expression);
      audioLabel.textContent = speaking ? "カレナが発話中" : "聞き取り中";
      audioDot.classList.toggle("active", speaking);
    } catch {
      speaking = false;
      characterLayers.forEach(layer => layer.classList.remove("speaking"));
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
    const blinkOnce = async () => {
      if (activeCharacter.hidden) return;
      try {
        const blinkSource = await getImage("blink.png");
        cancelCharacterTransition();
        ++renderVersion;
        renderingExpression = "";
        displayedExpression = "";
        const originalSource = activeCharacter.src;
        blinking = true;
        activeCharacter.src = blinkSource;
        await new Promise(resolve => setTimeout(resolve, 120 + Math.random() * 30));
        let selected;
        let source;
        do {
          selected = expression;
          try {
            source = await getImage(`${selected}.png`);
          } catch {
            try { source = await getImage("karena.png"); }
            catch { source = originalSource; }
          }
        } while (selected !== expression);
        activeCharacter.src = source;
        displayedExpression = selected;
        blinking = false;
      } catch { }
    };
    const blink = async () => {
      await blinkOnce();
      if (Math.random() < 0.2) {
        await new Promise(resolve => setTimeout(resolve, 180 + Math.random() * 100));
        await blinkOnce();
      }
      blinkTimer = setTimeout(blink, 2800 + Math.random() * 2200);
    };
    blinkTimer = setTimeout(blink, 2800 + Math.random() * 2200);
  }
})();
