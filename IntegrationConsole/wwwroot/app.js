(() => {
  const apiTokenDialog = document.querySelector("#auth-dialog");
  const authForm = document.querySelector("#auth-form");
  const tokenInput = document.querySelector("#token");
  const resetMemory = document.querySelector("#reset-memory");
  const authButton = authForm.querySelector("button");
  const authError = document.querySelector("#auth-error");
  const room = document.querySelector("#room");
  const character = document.querySelector("#character");
  const characterLayerContainer = document.querySelector("#character-layers");
  const faceLayers = [document.querySelector("#face-current"), document.querySelector("#face-next")];
  const mouthLayer = document.querySelector("#mouth-layer");
  const blinkLayer = document.querySelector("#blink-layer");
  const placeholder = document.querySelector("#placeholder");
  const messages = document.querySelector("#messages");
  const chatForm = document.querySelector("#chat-form");
  const messageInput = document.querySelector("#message");
  const sendButton = document.querySelector("#send");
  const audioLabel = document.querySelector("#audio-label");
  const audioDot = document.querySelector("#audio-dot");
  const images = new Map();
  const missingImages = new Set();
  const faceFiles = {
    happy: "face-happy.png",
    blushing: "face-blushing.png",
    wateryeyes: "face-watery.png"
  };
  const blinkFiles = {
    normal: "blink-normal.png",
    happy: "blink-happy.png",
    blushing: "blink-blushing.png",
    wateryeyes: "blink-watery.png"
  };
  const mouthFiles = { small: "mouth-small.png", open: "mouth-open.png" };
  const MOUTH_CLOSE_DELAY_MS = 100;
  let token = "";
  let authenticated = false;
  let expression = "normal";
  let displayedExpression = "normal";
  let requestedExpression = "normal";
  let activeFace = null;
  let transitionTarget = null;
  let renderVersion = 0;
  let blinking = false;
  let baseLoaded = false;
  let speaking = false;
  let statusPending = false;
  let blinkTimer;
  let mouthShape = "closed";
  let mouthCloseTimer;
  let mouthCloseTarget;
  let mouthRenderVersion = 0;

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
      loadCharacterImages();
      loadBaseImage();
      setExpression(expression);
      startBlinking();
      readEvents();
      refreshStatus();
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
    if (!response.ok) {
      const error = new Error(`Request failed (${response.status})`);
      error.status = response.status;
      throw error;
    }
    return response;
  }

  async function loadImage(name, target) {
    try {
      target.src = await getImage(name);
    } catch { }
  }

  function getImage(name) {
    if (missingImages.has(name)) return Promise.reject(new Error("Image is unavailable."));
    if (!images.has(name)) {
      const promise = request(`/images/${encodeURIComponent(name)}`)
        .then(response => response.blob())
        .then(URL.createObjectURL)
        .catch(error => {
          images.delete(name);
          if (error.status === 404) missingImages.add(name);
          throw error;
        });
      images.set(name, promise);
    }
    return images.get(name);
  }

  async function loadCharacterImages() {
    await Promise.allSettled([
      "face-happy.png", "face-blushing.png", "face-watery.png",
      "blink-normal.png", "blink-happy.png", "blink-blushing.png", "blink-watery.png",
      "mouth-small.png", "mouth-open.png"
    ].map(async name => {
      try {
        const image = new Image();
        image.src = await getImage(name);
        await image.decode();
      } catch { }
    }));
  }

  async function loadBaseImage() {
    try {
      character.src = await getImage("karena.png");
      await character.decode();
      characterLayerContainer.style.width = `${character.naturalWidth}px`;
      characterLayerContainer.style.height = `${character.naturalHeight}px`;
      character.hidden = false;
      placeholder.hidden = true;
      baseLoaded = true;
      setExpression(expression);
    } catch {
      character.hidden = true;
      placeholder.hidden = false;
    }
  }

  async function setExpression(nextExpression) {
    const selected = ["normal", "happy", "blushing", "wateryeyes"].includes(nextExpression)
      ? nextExpression
      : "normal";
    expression = selected;
    if (!baseLoaded || blinking || requestedExpression === selected) return;
    requestedExpression = selected;
    const version = ++renderVersion;
    cancelCharacterTransition();
    if (displayedExpression === selected) return;
    const fileName = faceFiles[selected];
    let source = null;
    if (fileName) {
      try { source = await getImage(fileName); }
      catch { }
    }
    if (version !== renderVersion || blinking) return;
    let target = null;
    if (source) {
      target = faceLayers.find(layer => layer !== activeFace);
      target.src = source;
      target.hidden = false;
      try { await target.decode(); } catch { }
      await new Promise(resolve => requestAnimationFrame(resolve));
      if (version !== renderVersion || blinking) return;
      target.classList.add("visible");
      transitionTarget = target;
    }

    if (activeFace) {
      activeFace.classList.remove("visible");
      await new Promise(resolve => setTimeout(resolve, 230));
      if (version !== renderVersion) return;
      activeFace.hidden = true;
    }
    activeFace = target;
    transitionTarget = null;
    displayedExpression = selected;
    if (target) target.hidden = false;
  }

  function cancelCharacterTransition() {
    if (transitionTarget) {
      transitionTarget.classList.remove("visible");
      transitionTarget.hidden = true;
      transitionTarget = null;
    }
    if (activeFace) activeFace.classList.add("visible");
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
      characterLayerContainer.classList.toggle("speaking", speaking);
      updateMouth(status.isSpeaking ? status.mouthShape : "closed");
      setExpression(status.expression);
      audioLabel.textContent = speaking ? "カレナが発話中" : "聞き取り中";
      audioDot.classList.toggle("active", speaking);
      scheduleStatusRefresh(speaking ? 50 : 200);
    } catch {
      speaking = false;
      characterLayerContainer.classList.remove("speaking");
      updateMouth("closed");
      audioLabel.textContent = "IntegrationConsole に接続待ち";
      audioDot.classList.remove("active");
      scheduleStatusRefresh(200);
    } finally {
      statusPending = false;
    }
  }

  function scheduleStatusRefresh(delay) {
    if (authenticated) setTimeout(refreshStatus, delay);
  }

  function updateMouth(target) {
    if (target === mouthShape) {
      if (mouthCloseTimer) {
        clearTimeout(mouthCloseTimer);
        mouthCloseTimer = null;
        mouthCloseTarget = null;
      }
      return;
    }
    if (target === "closed" || (target === "small" && mouthShape === "open")) {
      if (mouthCloseTimer && mouthCloseTarget !== target) {
        clearTimeout(mouthCloseTimer);
        mouthCloseTimer = null;
      }
      if (!mouthCloseTimer) {
        mouthCloseTarget = target;
        mouthCloseTimer = setTimeout(() => {
          mouthCloseTimer = null;
          mouthCloseTarget = null;
          showMouth(target);
        }, MOUTH_CLOSE_DELAY_MS);
      }
      return;
    }
    if (mouthCloseTimer) {
      clearTimeout(mouthCloseTimer);
      mouthCloseTimer = null;
      mouthCloseTarget = null;
    }
    showMouth(target);
  }

  async function showMouth(shape) {
    const version = ++mouthRenderVersion;
    mouthShape = shape;
    if (shape === "closed") {
      mouthLayer.classList.remove("visible");
      mouthLayer.hidden = true;
      return;
    }

    let source;
    try { source = await getImage(mouthFiles[shape]); }
    catch {
      if (version === mouthRenderVersion) {
        mouthLayer.classList.remove("visible");
        mouthLayer.hidden = true;
      }
      return;
    }
    if (version !== mouthRenderVersion) return;
    mouthLayer.src = source;
    mouthLayer.hidden = false;
    try { await mouthLayer.decode(); } catch { }
    if (version === mouthRenderVersion) mouthLayer.classList.add("visible");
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
      if (!baseLoaded || blinking) return;
      let selected;
      let blinkSource;
      do {
        selected = expression;
        try { blinkSource = await getImage(blinkFiles[selected]); }
        catch { return; }
      } while (selected !== expression);

      cancelCharacterTransition();
      ++renderVersion;
      blinking = true;
      blinkLayer.src = blinkSource;
      blinkLayer.hidden = false;
      blinkLayer.classList.add("visible");
      await new Promise(resolve => setTimeout(resolve, 120 + Math.random() * 30));
      blinkLayer.classList.remove("visible");
      blinkLayer.hidden = true;
      blinking = false;
      requestedExpression = displayedExpression;
      setExpression(expression);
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
