// Paints the transferred canvas a colour that changes every frame.
let ctx, n = 0;
onmessage = (e) => {
  ctx = e.data.canvas.getContext("2d");
  const frame = () => {
    n++;
    ctx.fillStyle = `rgb(${n % 256}, 200, 50)`;
    ctx.fillRect(0, 0, ctx.canvas.width, ctx.canvas.height);
    postMessage(n);
    requestAnimationFrame(frame);
  };
  requestAnimationFrame(frame);
};
